// Anchor: Source/SessionArchive/README.md
import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn, spawnSync } from 'node:child_process'
import { once } from 'node:events'
import { createInterface } from 'node:readline'
import { createHash } from 'node:crypto'
import { DatabaseSync } from 'node:sqlite'
import { zstdCompressSync } from 'node:zlib'
import { existsSync, mkdtempSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, dirname, relative, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const cli = fileURLToPath(new URL('../.work/SessionArchive/plugin/Heron.SessionArchive.dll', import.meta.url))
const mcp = fileURLToPath(new URL('../.work/SessionArchive/mcp/Heron.SessionArchive.MCP.dll', import.meta.url))
const hash = value => createHash('sha256').update(JSON.stringify(value)).digest('hex')
const lines = (...values) => values.map(v => JSON.stringify(v) + '\n').join('')
const time = '2020-03-01T00:00:00.000Z'
const id = 'aaaaaaaa-bbbb-cccc-dddd-123456789abc'
const save = (path, value) => { mkdirSync(dirname(path), {recursive: true}); writeFileSync(path, value) }
function fixture(t) {
  const tmp = resolve(tmpdir())
  const home = mkdtempSync(join(tmp, 'orchard-archive-'))
  t.after(() => {
    assert.equal(dirname(home), tmp)
    rmSync(home, {recursive: true, force: true})
  })
  const dir = join(home, '.ksf', 'session-archive')
  const index = () => JSON.parse(readFileSync(join(dir, 'index.json'), 'utf8')).sessions
  const snapshot = key => {
    const {provider, fingerprint} = index()[key]
    return JSON.parse(readFileSync(join(dir, provider, key, fingerprint + '.json'), 'utf8')).sessions[0]
  }
  function run(expected = 0) {
    const result = spawnSync('dotnet', [cli, 'run', '--home', home, '--trigger', 'pregel'], {
      encoding: 'utf8', env: {...process.env, HERON_AI_SESSION_ARCHIVE_DIR: join(home, 'other-profile')},
    })
    assert.equal(result.status, expected, result.stdout + result.stderr)
    return JSON.parse(result.stdout)
  }
  return {home, dir, run, index, snapshot}
}

test('history and the migrated chat have one key, keep the last complete version and learn only new completed turns', t => {
  const {home, run, index, snapshot} = fixture(t)
  const dsh = join(home, '.ksf', 'dsh')
  const base = join(dsh, 'sessions')
  const file = join(base, 'orchard', id, 'session.v4.jsonl.zstd')
  const key = hash(['heron-ai', dsh, id])
  const n = hash(relative(base, file)).slice(0,32)
  const chat = n.replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5')
  const src = join(home, '.ksf', 'maf', 'web', 'chats', chat + '.json')
  const doc = {id: chat, workspace: 'orchard', updated: 10, title: 'Fruit', dshSource: n.toUpperCase(), seed: [], rounds: []}
  save(file, Buffer.concat([
    zstdCompressSync(lines({type:'session',version:4,id,createdAt:1,cwd:'orchard'})),
    zstdCompressSync(lines({seq:1,time:2,type:'user/message',data:{source:{kind:'user'},content:[{type:'text',text:'plant pears'}]}}))
  ]))
  save(join(dsh, 'storages', 'session_projcache', 'sessions', id+'.json'),
    JSON.stringify({record:{identity:{cwd:'orchard',createdAt:1}, rows:{title:{val:'Early harvest'}}}}))
  save(src, JSON.stringify({...doc,title:''}))
  assert.equal(run().saved, 1)
  assert.equal(snapshot(key).title, 'Early harvest')
  assert.equal(index()[key].source_length, readFileSync(src).length)
  assert.equal(run().unchanged, 1)
  // Editing just the imported document must invalidate the pair without creating a second identity.
  save(src, JSON.stringify(doc))
  assert.equal(run().saved, 1)
  assert.equal(snapshot(key).title, 'Fruit')
  assert.deepEqual(Object.keys(index()), [key])
  assert.equal(snapshot(key).messages[0].text, 'plant pears')
  assert.equal(run().unchanged, 1)
  const previous = index()[key].fingerprint
  save(file, 'invalid frame')
  assert.equal(run(1).status, 'partial')
  assert.equal(index()[key].fingerprint, previous)
  save(file, zstdCompressSync(lines({type:'session',version:4,id,createdAt:1,cwd:'orchard'})))
  save(src, JSON.stringify({...doc, dshSource:null, seed:[{role:'user',text:'copied'}], rounds:[
    {id:'a',started:5,status:'completed',items:[{role:'user',text:'pick fruit'}, {role:'tool',text:'count',toolOutput:'hidden'},
      {role:'assistant',parent:'child',text:'hidden'}, {role:'assistant',text:'password=hidden'}]}
  ]}))
  assert.equal(run().saved, 1)
  assert.deepEqual(Object.keys(index()), [key])
  const session = snapshot(key)
  assert.equal(session.source, 'maf')
  assert.equal(session.messages[0].memory_eligible, false)
  assert.equal(session.messages[1].memory_eligible, true)
  assert.doesNotMatch(JSON.stringify(session), /hidden/)
  assert.equal(session.messages[2].tool_calls[0].name, 'count')
  // Older scheduled runs may have only a path. They must not become memory-training input.
  const scheduled = {...doc, workspace:join(home,'automation','script-runs','season'),
    rounds:[{id:'a',started:5,status:'completed',items:[{role:'user',text:'seasonal report'}]}]}
  save(src, JSON.stringify(scheduled))
  assert.equal(run().saved, 1)
  assert.equal(index()[key].automation,true)
  assert.equal(snapshot(key).messages[0].memory_eligible,false)
})

test('provider logs keep their distinct keys and export only public messages without running an agent', t => {
  const {home, dir, run, index, snapshot} = fixture(t)
  const codex = join(home, '.codex')
  const log = join(codex, 'sessions', 'fruit.jsonl')
  save(log+'.zst', zstdCompressSync(lines(
    {type:'session_meta',payload:{id}},
    {type:'response_item',timestamp:time,payload:{role:'user',type:'message',content:'pears'}},
    {type:'response_item',timestamp:time,payload:{role:'assistant',channel:'analysis',type:'message',content:'hidden'}})))
  const db = new DatabaseSync(join(codex,'state_5.sqlite'))
  db.exec('CREATE TABLE threads(id,source,rollout_path,title,cwd,created_at,updated_at)')
  db.prepare('INSERT INTO threads VALUES (?,?,?,?,?,?,?)').run(id,'cli',log,'Fruit','orchard',1,2)
  db.prepare('INSERT INTO threads VALUES (?,?,?,?,?,?,?)').run('nested','subagent',log,'hidden','orchard',1,2)
  db.close()
  const claude = join(home,'.claude')
  const file = join(claude,'projects','orchard',id+'.jsonl')
  save(file,lines({type:'assistant',timestamp:time,sessionId:id,cwd:'orchard',message:{role:'assistant',
    content:[{type:'thinking',thinking:'hidden'},{type:'text',text:'plums'}]}}))
  const agy = join(home,'.gemini','antigravity')
  save(join(agy,'brain',id,'.system_generated','logs','transcript_full.jsonl'),
    lines({type:'USER_INPUT',created_at:time,step_index:1,content:'apples'}, {type:'GENERIC',content:'hidden'}))
  const meta = new DatabaseSync(join(agy,'conversation_summaries.db'))
  meta.exec('CREATE TABLE conversation_summaries(conversation_id,title,last_modified_time,nesting_depth,parent_conversation_id)')
  meta.prepare('INSERT INTO conversation_summaries VALUES (?,?,?,?,?)').run(id,'Fruit',time,0,null)
  meta.close()
  const records = [['codex',codex,'pears'],['claude-code',claude,'plums'],['antigravity',agy,'apples']]
  assert.equal(run().saved, records.length)
  for (const [provider,folder,text] of records) {
    const key = hash([provider,folder,id])
    const record = snapshot(key)
    assert.equal(record.messages[0].text,text)
    assert.doesNotMatch(JSON.stringify(record), /hidden/)
    assert.match(readFileSync(join(dir,provider,key,index()[key].fingerprint+'.md'),'utf8'),new RegExp(text))
  }
  assert.equal(run().unchanged,records.length)
  const before = index()
  const key = hash(['claude-code',claude,id])
  rmSync(join(dir,'claude-code',key,before[key].fingerprint+'.md'))
  save(file, readFileSync(file,'utf8')+'{"incomplete"')
  assert.equal(run().partial,1)
  assert.deepEqual(index(),before)
  save(file,'invalid\n')
  assert.equal(run(1).failed,1)
  assert.deepEqual(index(),before)
})

test('the stdio memory tool only exposes redacted summaries tied to the host project', {timeout: 15000}, async t => {
  const {home} = fixture(t)
  const memory = join(home,'.ksf','session-memory')
  const local = join(home,'west','pears'), other = join(home,'east','pears')
  const alt = join(home,'trees'), shared = join(home,'shared')
  const folder = join(memory,'data','data')
  for (const path of [folder, local, other]) mkdirSync(path, {recursive: true})
  const db = new DatabaseSync(join(folder,'coding_memory_cv.db'))
  db.exec("CREATE TABLE coding_memory_meta(experience_id, task, solution, workspace_id, updated_at, created_at, session_id, branch, source);" +
          "CREATE TABLE working_fact(fact_id, subject, statement, workspace_id, created_at, session_id, status, branch, source)")
  const put = db.prepare("INSERT INTO coding_memory_meta VALUES (?, 'Orchard', ?, ?, null, ?, 'private-session', NULL, 'heron-ai')")
  for (const [key,path] of [['current',local],['alternate',alt],['mixed',local],['conflict',shared],['other',other],
    ['unknown','pears'],['multiroot',local]]) put.run(key, key === 'current' ? 'Seasonal fruit password=hiddenvalue' : key, path, time)
  db.exec("INSERT INTO working_fact VALUES ('inactive', 'Orchard', 'rejected', '', null, '', 'closed', NULL, 'heron-ai')")
  db.close()
  save(join(memory,'workspace-aliases.json'), JSON.stringify({version:1, groups:[
    {root:local, paths:[alt, shared]}, {root:other, paths:[shared]}]}))
  save(join(memory,'card-metadata.json'), JSON.stringify({
    current:{evidence:[{text:'secret transcript'}]},
    mixed:{source_workspaces:[{primary_root:local}, {primary_root:other}]},
    multiroot:{source_workspaces:[{primary_root:local,roots:[local,other]}]}
  }))
  const env = {...process.env, HERON_SESSION_ARCHIVE_PROFILE:home, HERON_MCP_WORKSPACE:''}
  assert.equal(spawnSync('dotnet', [mcp], {env}).status,2)
  const proc = spawn('dotnet', [mcp], {env:{...env,HERON_MCP_WORKSPACE:local}, windowsHide:true})
  const done = once(proc,'close')
  t.after(() => { if (proc.exitCode == null) proc.kill() })
  let errors = ''
  proc.stderr.on('data', chunk => {errors += chunk})
  const iter = createInterface({input:proc.stdout})[Symbol.asyncIterator]()
  let id = 0
  async function rpc(method, params, notify = false) {
    const call = notify ? {} : {id:++id}
    proc.stdin.write(JSON.stringify({jsonrpc:'2.0', ...call, method, params})+'\n')
    if (notify) return
    while (true) {
      const line = await iter.next()
      assert.ok(!line.done,errors)
      const reply = JSON.parse(line.value)
      if (reply.id !== id) continue
      assert.equal(reply.error,undefined, JSON.stringify(reply.error))
      return reply.result
    }
  }
  await rpc('initialize',{protocolVersion:'2025-06-18',capabilities:{},clientInfo:{name:'orchard-test',version:'1'}})
  await rpc('notifications/initialized',{},true)
  const {tools} = await rpc('tools/list',{})
  assert.deepEqual(tools.map(t => t.name),['memory_search'])
  assert.deepEqual(Object.keys(tools[0].inputSchema.properties).sort(),['edits','history','limit','query','scene','source'])
  const results = await rpc('tools/call',{name:'memory_search',arguments:{query:'Orchard'}})
  // The fixture has no HY runtime: fail closed, never fall back to cached text.
  assert.ok(results.isError)
  assert.doesNotMatch(JSON.stringify(results.content), /hiddenvalue|secret transcript|private-session/)
  proc.stdin.end()
  assert.equal((await done)[0],0,errors)
})

// Anchor: Source/SessionArchive/README.md#transfer
test('a portable archive merges session history and restores WAL-backed memory while keeping local settings and raw chats', t => {
  const source = fixture(t), target = fixture(t)
  const file = join(source.home, 'orchard.ksfarchive')
  const memory = profile => join(profile.home, '.ksf', 'session-memory')
  const chat = (profile, uid) => join(profile.home, '.ksf', 'maf', 'web', 'chats', uid + '.json')
  const writeChat = (profile, id, text) => save(chat(profile, id), JSON.stringify({id, seed:[], updated:10,
    rounds:[{id:'r1', status:'completed', started:1, items:[{role:'user', text}]}]}))
  function transfer(command, profile, ...args) {
    return spawnSync('dotnet', [cli, command, '--home', profile.home, '--file', file, ...args],
      {encoding:'utf8', env:{...process.env, USERNAME:profile === source ? 'Grower' : 'Picker'}})
  }
  writeChat(source, id, 'plant pears')
  source.run()
  const [key] = Object.keys(source.index())
  const {provider, fingerprint} = source.index()[key]
  writeChat(source, id, 'pick ripe pears')
  const dbFile = join('data', 'data', 'coding_memory_cv.db')
  const vector = join('data', 'data', 'vector_db', id, 'data_level0.bin')
  save(join(memory(source), vector), Buffer.from([0, 255, 12]))
  const analysis = join('data', 'logs', 'pipeline', 'harvest.log')
  save(join(memory(source), analysis), 'fruit count')
  const chroma = new DatabaseSync(join(memory(source), 'data', 'data', 'vector_db', 'chroma.sqlite3'))
  try { chroma.exec('CREATE TABLE orchard_segments(id)') } finally { chroma.close() }
  save(join(memory(source), 'card-metadata.json'), JSON.stringify({pear:{evidence:[{session_id:key}]}}))
  save(join(memory(source), 'recall-stats.json'), '{"pear":{"count":7}}')
  save(join(memory(source), 'embedder.key'), 'source-only')
  save(join(memory(source), 'settings.json'), '{"llm_provider":"orchard","embedder_model":"plum","embedding_dims":16}')
  const db = new DatabaseSync(join(memory(source), dbFile))
  try {
    db.exec('PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE coding_memory_meta(experience_id, session_id)')
    db.prepare('INSERT INTO coding_memory_meta VALUES (?, ?)').run('pear', key)
    const exported = transfer('export', source)
    assert.equal(exported.status, 0, exported.stderr)
    const counts = JSON.parse(exported.stdout)
    assert.equal(counts.sessions, 1)
    assert.equal(counts.versions, 2)
    assert.equal(source.index()[key].fingerprint, fingerprint)
  } finally { db.close() }

  const localId = 'bbbbbbbb-cccc-dddd-eeee-000000000001'
  writeChat(target, localId, 'local harvest')
  target.run()
  const [localKey] = Object.keys(target.index())
  const settings = join(memory(target), 'settings.json')
  const stats = join(memory(target), 'recall-stats.json')
  const keyFile = join('data', 'data', 'local.txt')
  save(join(memory(target), keyFile), 'test-only')
  save(settings, '{"llm_provider":"local","embedder_key_file":"data/data/local.txt"}')
  save(stats, '{"plum":{"count":4}}')
  assert.notEqual(transfer('import', target).status, 0)
  assert.equal(readFileSync(stats, 'utf8'), '{"plum":{"count":4}}')
  const imported = transfer('import', target, '--replace')
  assert.equal(imported.status, 0, imported.stderr)
  assert.equal(target.snapshot(localKey).messages[0].text, 'local harvest')
  assert.equal(target.snapshot(key).messages[0].text, 'pick ripe pears')
  for (const ext of ['.json', '.md'])
    assert.match(readFileSync(join(target.dir, provider, key, fingerprint + ext), 'utf8'), /plant pears/)
  for (const name of ['card-metadata.json', 'recall-stats.json', vector, analysis])
    assert.deepEqual(readFileSync(join(memory(target), name)), readFileSync(join(memory(source), name)))
  const copy = new DatabaseSync(join(memory(target), dbFile), {readOnly:true})
  try { assert.equal(copy.prepare("SELECT session_id FROM coding_memory_meta WHERE experience_id='pear'").get().session_id, key) }
  finally { copy.close() }
  assert.equal(existsSync(join(memory(target), 'embedder.key')), false)
  assert.equal(readFileSync(join(memory(target), keyFile), 'utf8'), 'test-only')
  assert.deepEqual(JSON.parse(readFileSync(settings, 'utf8')), {llm_provider:'local',
    embedder_key_file:'data/data/local.txt', embedder_model:'plum', embedding_dims:16})
  assert.equal(JSON.parse(readFileSync(join(memory(target), 'hy-identity.json'), 'utf8')).user_id, 'grower')
  assert.match(readFileSync(chat(target, localId), 'utf8'), /local harvest/)
  assert.equal(existsSync(chat(target, id)), false)

  // A failed restore must leave both parts of the local snapshot untouched.
  const before = target.index()
  assert.equal(transfer('import', target, '--replace').status, 0)
  assert.deepEqual(target.index(), before)
  save(stats, '{"pear":{"count":9}}')
  save(file, readFileSync(file).subarray(0, -32))
  assert.equal(transfer('import', target, '--replace').status, 1)
  assert.deepEqual(target.index(), before)
  assert.equal(readFileSync(stats, 'utf8'), '{"pear":{"count":9}}')
})

// Anchor: Source/SessionArchive/README.md#audit
test('audit counts complete archive versions by export day, preserves empty days, and carries the earlier window into the trend', t => {
  const {home, dir} = fixture(t)
  function version(provider, token, date, complete = true) {
    const stem = join(dir, provider, hash('same-session'), hash(token))
    save(stem + '.json', JSON.stringify({exported_at: date.toISOString(), sessions: [{updated_at: '2000-01-01T01:00:00Z'}]}))
    if (complete) save(stem + '.md', '')
  }
  const day = n => new Date(Date.UTC(2026, 5, 12 + n, 10))
  const folder = join(home, '.ksf', 'session-memory', 'data', 'data')
  mkdirSync(folder, {recursive: true})
  const db = new DatabaseSync(join(folder, 'coding_memory_cv.db'))
  db.exec('CREATE TABLE coding_memory_meta(created_at TEXT); CREATE TABLE working_fact(created_at TEXT,status TEXT);')
  const today = new Date(); today.setHours(0, 0, 0, 0)
  const prev = new Date(today); prev.setDate(prev.getDate() - 1)
  const earlier = new Date(today); earlier.setDate(earlier.getDate() - 4)
  version('codex', 'v1', prev); version('codex', 'v2', prev); version('heron-ai', 'dsh', earlier)
  version('heron-ai', 'partial-pair', prev, false); version('codex', 'out-of-range', day(-5000))
  db.prepare('INSERT INTO coding_memory_meta VALUES (?)').run(prev.toISOString())
  db.prepare('INSERT INTO working_fact VALUES (?,?)').run(prev.toISOString(), 'active')
  db.prepare('INSERT INTO working_fact VALUES (?,?)').run(prev.toISOString(), 'inactive')
  db.close()
  function audit(metric) {
    const result = spawnSync('dotnet', [cli, 'audit', '--home', home, '--metric', metric, '--days', '3'], {encoding: 'utf8'})
    assert.equal(result.status, 0, result.stderr)
    return JSON.parse(result.stdout)
  }
  const archive = audit('archive')
  assert.deepEqual(archive.days.map(d => d.total), [0, 2, 0])
  assert.equal(archive.days[1].counts[archive.series.findIndex(s => s.key === 'codex')], 2)
  assert.equal(archive.days[1].mean, 3 / 7)
  assert.equal(archive.skipped, 1)
  assert.deepEqual(audit('memory').days.map(d => d.counts), [[0,0], [1,1], [0,0]])
})

// Anchor: Source/SessionArchive/README.md#tool-summary
test('readable archival groups adjacent tool calls without crossing dialogue or changing structured footprints', t => {
  const {home, dir, run, index, snapshot} = fixture(t)
  const doc = {id, title:'工具压缩验收', seed:[], updated:100, rounds:[{id:'r1', started:99, status:'completed', items:[
    {role:'user',text:'问候'}, {role:'tool',text:'load_skill'}, {role:'tool',text:'exec_command',status:'failed',toolOutput:'RAW_STDOUT'},
    {role:'tool',text:'exec_command'}, {role:'assistant',text:'仍保留这段正文'}, {role:'tool',text:'exec_command'}, {role:'assistant',text:'完成'}
  ]}]}
  save(join(home, '.ksf', 'maf', 'web', 'chats', `${id}.json`), JSON.stringify(doc))
  assert.equal(run().saved, 1)
  const key = Object.keys(index())[0]
  const {provider, fingerprint} = index()[key]
  const md = readFileSync(join(dir, provider, key, `${fingerprint}.md`), 'utf8')
  assert.match(md, /> 工具调用 3 次（失败 1 次）：`load_skill` · `exec_command` ×2/u)
  assert.match(md, /仍保留这段正文\s+> 工具调用 1 次：`exec_command`/u)
  assert.doesNotMatch(md, /RAW_STDOUT/u)
  assert.deepEqual(snapshot(key).messages.flatMap(x => x.tool_calls ?? []).map(x => x.name),
    ['load_skill','exec_command','exec_command','exec_command'])
  assert.equal(run().unchanged, 1)
})

test('archives only confirmed bounded MAF patches with recorded branch, and does not export the patch', t => {
  const {home, dir, run, index, snapshot} = fixture(t)
  const root = join(home, 'orchard')
  const maf = join(home,'.ksf','maf')
  const key = hash(['heron-ai',maf,id])
  const branch = 'feature/replant'
  const patch = (path, lines, truncated = false) => ({truncated, diffs: [{path, oldStart: 2, newStart: 2, lines}]})
  const tool = (patch, status = 'completed') => ({role:'tool', text:'apply_patch', status, patch, toolInput:'raw-input', toolOutput:'raw-output'})
  save(join(maf,'web','chats',id+'.json'), JSON.stringify({id, title:'orchard', workspace:root, updated:20, seed:[], rounds:[
    {id:'one',started:10,status:'completed',gitBranch:branch,items:[{role:'user',text:'change fruit'},
      tool(patch('fruit.txt',['-apple','+edit-evidence-pear'])),tool(patch('wrong.txt',['+must-not-appear']),'failed'),
      tool(patch('secret.txt',['+password=must-not-appear'])),tool(patch('partial.txt',['+must-not-appear'],true)),
      tool(patch('../outside.txt',['+must-not-appear'])),{role:'assistant',text:'done'}]},
    {id:'two',started:15,status:'completed',items:[{role:'user',text:'next'},tool(patch('fruit.txt',['+must-not-appear'])),
      {role:'assistant',text:'no branch'}]}
  ]}))
  run()
  assert.doesNotMatch(JSON.stringify(snapshot(key)), /edit-evidence-pear|applied_patch/)
  save(join(home,'.ksf','session-memory','settings.json'), JSON.stringify({capture_edit_history:true}))
  run()
  const session = snapshot(key)
  assert.equal(session.messages[0].git_branch, branch)
  assert.deepEqual(session.messages[1].tool_calls[0].applied_patch,
    [{path:'fruit.txt',old_start:2,new_start:2,lines:['-apple','+edit-evidence-pear']}])
  assert.doesNotMatch(JSON.stringify(session), /must-not-appear|raw-input|raw-output/)
  const fingerprint = index()[key].fingerprint
  const markdown = readFileSync(join(dir,'heron-ai',key,fingerprint+'.md'),'utf8')
  assert.doesNotMatch(markdown, /edit-evidence-pear|must-not-appear/)
})
