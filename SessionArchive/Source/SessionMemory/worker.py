"""Incremental memory writer for local agent sessions, invoked by SessionMemory.Graph.csx.

Two read-only inputs feed one store. Heron (DSH) sessions are read natively from ~/.ksf/dsh/sessions, where
tool results are available to the extractor. MAF, Codex, Claude Code and Antigravity sessions are read from the
session-archive output (index.json and each session's latest JSON): redacted visible text plus compact tool
footprints. A finished turn is the unit of work. One run is three commands sharing a work directory:
  freeze   snapshot the turns that ended since the previous run into manifest.json; the first run of each
           source records a baseline and takes nothing older than --backfill-days
  extract  write the frozen turns that have no success yet; the graph calls it once per round, so a
           failed turn is retried within the run. Each written card records its source session as
           evidence (the archive session id the archive tools accept)
  commit   checkpoint only handled turns; a failed turn stays pending for the next run
Realtime ingestion scans completed Heron turns since activation. It shares the extractor, store lock
and durable HY receipts with the scheduled job, and records its scan progress separately.
results.json keeps every turn's outcome and the memories it produced. Each command prints one JSON
summary line on stdout; progress goes to stderr.

`cards` serves the archive panel and Agent tools: one JSON request on stdin (list / search / get / create /
update / delete / merge_draft / merge). Listing and search read the store read-only; every change goes through
hy-memory so vectors follow the text, holds the same lock as extract, and first appends the card's
previous content to card-edits.jsonl.
"""
import argparse, asyncio, hashlib, json, ntpath, os, posixpath, re, subprocess, sys, tempfile, threading, time, uuid
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, nullcontext
from datetime import datetime, timezone
from pathlib import Path

TOOL_RESULT_LIMIT = 2000  # Tool output is cut so one turn stays a reasonable extraction prompt.
STATE_SCHEMA = 'session-memory/state-v1'


def log(text):
    print(text, file=sys.stderr, flush=True)


# Same rules as ../redaction.mjs, applied before any text leaves the machine.
def redact(text):
    text = re.sub(r'-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----[\s\S]*?-----END (?:RSA |EC |OPENSSH )?PRIVATE KEY-----',
                  '[redacted private key]', text)
    text = re.sub(r'\b(?:sk-(?:proj-|ant-)?[A-Za-z0-9_-]{16,}|ck_[A-Za-z0-9._-]{20,}|AIza[A-Za-z0-9_-]{25,}|tvly-[A-Za-z0-9_-]{16,}'
                  r'|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})', '[redacted]', text)
    text = re.sub(r'\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+', '[redacted]', text)
    return re.sub(r'''((?:api[ _-]?key|authorization|access[ _-]?token|password|密钥|密码)\s*["']?\s*(?:[=:：]|是|为)\s*["']?)(?:Bearer\s+)?[^\s,"';<>\\]+''',
                  r'\1[redacted]', text, flags=re.I)


def read_events(path):
    import zstandard
    with open(path, 'rb') as f:
        raw = zstandard.ZstdDecompressor().stream_reader(f).read()
    return [json.loads(line) for line in raw.decode('utf-8').splitlines() if line.strip()]


def parse_session(events):
    """Header, title and the finished turns as OpenAI-format message lists."""
    header = events[0] if events and events[0].get('type') == 'session' else {}
    title, turns, current = '', {}, None
    for e in events:
        t, d = e.get('type'), e.get('data') or {}
        if t == 'session/title':
            title = d.get('title') or title
        elif t == 'session/end-seed' and d.get('inherited'):
            # A fork or seeded child starts with a copy of its parent's turns; those were extracted from the parent.
            for done in turns.values():
                done['inherited'] = True
        elif t == 'turn/start':
            current = {'turn': d.get('turn'), 'messages': []}
        elif t == 'turn/end' and current is not None and d.get('turn') == current['turn']:
            current['ended_at'] = e.get('time')
            turns[current['turn']] = current
            current = None
        elif current is None:
            continue
        elif t == 'user/message':
            text = '\n'.join(b.get('text', '') for b in d.get('content', []) if b.get('type') == 'text')
            if (d.get('source') or {}).get('kind') == 'user' and text.strip():
                current['messages'].append({'role': 'user', 'content': redact(text)})
        elif t == 'assistant/message':
            blocks = (d.get('message') or {}).get('content', [])
            text = '\n'.join(b.get('text', '') for b in blocks if b.get('type') == 'text')
            calls = [{'id': b['id'], 'type': 'function',
                      'function': {'name': b['name'], 'arguments': redact(json.dumps(b.get('arguments'), ensure_ascii=False)
                                                                          if not isinstance(b.get('arguments'), str) else b['arguments'])}}
                     for b in blocks if b.get('type') == 'tool-call']
            if text or calls:
                msg = {'role': 'assistant', 'content': redact(text)}
                if calls:
                    msg['tool_calls'] = calls
                current['messages'].append(msg)
        elif t == 'tool/result':
            m = d.get('message') or {}
            text = '\n'.join(b.get('text', '') for b in m.get('content', []) if b.get('type') == 'text')
            if len(text) > TOOL_RESULT_LIMIT:
                text = text[:TOOL_RESULT_LIMIT] + f'\n…（截断，原长 {len(text)} 字符）'
            current['messages'].append({'role': 'tool', 'tool_call_id': m.get('toolCallId', ''), 'content': redact(text)})
    return header, title, [turns[k] for k in sorted(turns)]


# A turn is worth extracting only when the user took part in it: asked, corrected, decided or added facts.
# Turns where the user only waved the agent on ("continue", "sure", "ok") produce process diaries, not memory.
# The signal is the user's own text, never the model's self-reported confidence.
ACK_PATTERN = re.compile(
    r'继续|接着|好的|好吧|好|嗯+|哦|可以|行|没问题|对的|对|是的|是|收到|谢谢|辛苦了?|直接做|直接|开始吧?|做吧|去做吧?|'
    r'你来|你做|你去|你看着办|搞吧|冲|全部|都|就这样|按你说的|按建议|同意|确认|实施|执行|推进|动手|干|做|改|开干|吧|啊|呀|把|了|'
    r'\bgo on\b|\bgo ahead\b|\bcontinue\b|\bproceed\b|\bok(?:ay)?\b|\byes\b|\byep\b|\bsure\b|\bthanks?\b|\blgtm\b|\bgo\b|\bdo it\b',
    re.I)
# Corrections, questions and frustration all mean the user is steering; they count however short.
SUBSTANCE_MARKERS = re.compile(r'不对|不是|错了|有问题|不行|别|不要|应该|改成|换成|改为|而是|为什么|怎么|是否|吗|呢|[?？]|'
                               r'弱智|蠢|傻|妈的|操|卧槽|狗屎|垃圾|恶心|服了|离谱|丑|说人话|啥|什么|停|挂了|'
                               r'\bwhy\b|\bhow\b|\bwrong\b|\binstead\b|\bshould\b|\bdon\'t\b|\bnot\b', re.I)
SUBSTANCE_MIN = 3
# Blocks the client injects into the user message; answers to the agent's questions and pasted text stay.
INJECTED_BLOCKS = re.compile(r'<(turn_aborted|command-name|command-message|command-args|local-command-stdout|local-command-stderr|'
                             r'external_browser_tabs|image|system-reminder|environment_context)\b[^>]*>[\s\S]*?</\1>', re.I)


def user_substance(text):
    """Characters the user contributed beyond acknowledgements; a marker of correction or question counts fully."""
    text = INJECTED_BLOCKS.sub(' ', text or '')
    if SUBSTANCE_MARKERS.search(text):
        return max(len(text.strip()), SUBSTANCE_MIN)  # a short correction is still steering
    rest = ACK_PATTERN.sub('', text)
    return len(re.sub(r'[\s\W_]+', '', rest))


def substantive(turn):
    return any(user_substance(m['content']) >= SUBSTANCE_MIN for m in turn['messages'] if m['role'] == 'user')


def skip_idle(turns, manifest, source):
    """Drops turns without substantive user input and counts them per source in the manifest."""
    kept = [t for t in turns if substantive(t)]
    if len(kept) < len(turns):
        skipped = manifest.setdefault('skipped', {})
        skipped[source] = skipped.get(source, 0) + len(turns) - len(kept)
    return kept


def automation_path(cwd, ksf_home):
    if not cwd:
        return False
    absolute = os.path.normcase(os.path.abspath(cwd))
    if absolute.startswith(os.path.normcase(ksf_home) + os.sep):
        return True
    path = '/' + cwd.replace('\\', '/').strip('/').lower() + '/'
    return (any(part in path for part in (
        '/.ksf/automation/', '/ksfdata/automation/', '/devkitclientdata/aichat/workspaces/',
        '/devkitclientdata/daily-perf/schedules/', '/ksf/workspaces/', '/dsh-automation-validation/',
        '/script-runs/', '/graph-runs/', '/triage-runs/', '/automation/runs/', '/automation/schedules/'))
        or ('/pregel/' in path and ('/runs/' in path or '/schedules/' in path)))


def eligible(header, ksf_home):
    """Keep delegated and generated runs out of the personal memory index."""
    if header.get('origin') in ('automation', 'subagent') or header.get('parentSession'):
        return False
    return header.get('delegationDepth', 0) == 0 and not automation_path(header.get('cwd'), ksf_home)


class MafAdapter:
    """HY expects an OpenAI URL. Only the fixed memory model and plain chat input cross this boundary."""

    def __init__(self, args):
        import hmac
        import secrets
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

        self.args = args
        self.token = secrets.token_urlsafe(32)
        adapter = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_POST(self):
                if self.path != '/v1/chat/completions' or not hmac.compare_digest(
                        self.headers.get('Authorization', '').encode(), ('Bearer ' + adapter.token).encode()):
                    return self.send_error(403)
                try:
                    size = int(self.headers.get('Content-Length', 0))
                    if not 0 < size <= 4 * 1024 * 1024:
                        return self.send_error(413)
                    result = json.dumps(adapter.chat(json.loads(self.rfile.read(size)))).encode()
                except (ValueError, TypeError, KeyError):
                    return self.send_error(400)
                except Exception:
                    return self.send_error(502)
                self.send_response(200)
                self.send_header('Content-Type', 'application/json')
                self.send_header('Content-Length', str(len(result)))
                self.end_headers()
                self.wfile.write(result)

        self.server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        self.url = f'http://127.0.0.1:{self.server.server_port}/v1'
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()

    def chat(self, body):
        messages = body.get('messages')
        if (body.get('stream') or body.get('tools') or not isinstance(messages, list) or not messages
                or any(not isinstance(m, dict) or m.get('role') not in ('system', 'user', 'assistant')
                       or not isinstance(m.get('content'), str) for m in messages)):
            raise ValueError('Expected plain chat messages')
        host = os.environ.get('KSF_AI_HOST_ROOT') or os.environ.get('HERON_AI_RUNTIME_ROOT')
        local = Path(os.environ.get('LOCALAPPDATA', Path.home() / 'AppData' / 'Local')) / 'KsfData'
        root = Path(host) if host else local / 'ksf_ai' / 'current' / 'AIHost'
        name = 'KsfAI.exe' if os.name == 'nt' else 'Heron.AI.MAF.dll'
        binary = root / 'maf' / name
        if not binary.is_file():
            binary = root / name
        if not binary.is_file():
            raise RuntimeError('未找到 KsfAI MAF，请先启动客户端的 AI 助手。')
        command = [str(binary.resolve())] if os.name == 'nt' else ['dotnet', str(binary.resolve())]
        with tempfile.TemporaryDirectory(prefix='memory-maf-') as folder:
            run = Path(folder)
            request = {'protocol': 1, 'stateRoot': os.environ.get('KSF_STATE_DIR') or str(Path.home() / '.ksf'),
                       'localRoot': str(local), 'runDirectory': folder, 'workspace': folder,
                       'provider': self.args.llm_provider, 'model': self.args.llm_model,
                       'access': 'none', 'synthesisOnly': True, 'tools': [], 'skills': [], 'mcp': [],
                       'thoughtLevel': self.args.llm_reasoning_effort or None,
                       'prompt': '根据提供的对话完成记忆整理。遵循对话中请求的输出格式，仅返回结果。'}
            save_state(str(run / 'request.json'), request)
            (run / 'instructions.md').write_text('\n'.join(m['content'] for m in messages if m['role'] == 'system'),
                                                 encoding='utf-8')
            save_state(str(run / 'evidence.json'), [m for m in messages if m['role'] != 'system'])
            result = subprocess.run(command + ['--automation', folder], cwd=folder, timeout=580,
                                    stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                    creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            if result.returncode:
                raise RuntimeError('MAF 记忆归纳失败，请检查所选渠道和模型配置。')
            text = (run / 'result.md').read_text(encoding='utf-8-sig').strip()
            if not text:
                raise RuntimeError('MAF 没有返回记忆整理结果。')
        return {'id': 'chatcmpl-' + uuid.uuid4().hex, 'object': 'chat.completion', 'created': int(time.time()),
                'model': self.args.llm_model,
                'choices': [{'index': 0, 'message': {'role': 'assistant', 'content': text}, 'finish_reason': 'stop'}]}


def open_adapter(args, dsh_home):
    return MafAdapter(args)


def save_state(path, state):
    tmp = path + '.tmp'
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(state, f, ensure_ascii=False, indent=1)
    os.replace(tmp, path)


def load_json(path, default=None):
    if not os.path.exists(path):
        return default
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def add_memory_arguments(parser):
    parser.add_argument('--state-dir', required=True)
    parser.add_argument('--settings-sha256', help='require the saved settings snapshot selected by the scheduled run')
    parser.add_argument('--backfill-days', type=float)
    parser.add_argument('--embedder-url')
    parser.add_argument('--embedder-key-file')
    parser.add_argument('--embedder-model')
    parser.add_argument('--embedding-dims', type=int)
    parser.add_argument('--llm-provider')
    parser.add_argument('--llm-model')
    parser.add_argument('--llm-reasoning-effort')
    parser.add_argument('--extract-workers', type=int, choices=range(1, 9))


def resolve_memory_settings(args):
    root = Path(args.state_dir)
    settings_path = root / 'settings.json'
    if args.settings_sha256:
        data = settings_path.read_bytes()
        if hashlib.sha256(data).hexdigest().lower() != args.settings_sha256.lower():
            raise ValueError('运行期间记忆设置已更改，请在下一次运行中使用新设置。')
        settings = json.loads(data.decode('utf-8-sig'))
        if not isinstance(settings, dict):
            raise ValueError('记忆设置必须是 JSON 对象。')
    else:
        settings = load_json(settings_path, {}) or {}
    legacy = {}
    embedding_fields = ('embedder_url', 'embedder_model', 'embedding_dims', 'embedder_key_file')
    if not args.settings_sha256 and not settings_path.exists():
        for item in (load_json(root / 'Input.json', {}) or {}).get('with', []):
            legacy.update((key, item[key]) for key in (*embedding_fields, 'backfill_days') if key in item and item[key] is not None)

    defaults = {'embedder_url': '', 'embedder_model': 'qwen3-embedding-4b', 'embedding_dims': 2560,
                'llm_provider': 'codebuddy', 'llm_model': 'deepseek-v4.1-flash', 'llm_reasoning_effort': '',
                'backfill_days': 0, 'extract_workers': 3}
    for field, default in defaults.items():
        if args.settings_sha256 or getattr(args, field) is None:
            setattr(args, field, settings.get(field, legacy.get(field, default)))
    if args.settings_sha256 or args.embedder_key_file is None:
        args.embedder_key_file = str(root / (settings.get('embedder_key_file') or legacy.get('embedder_key_file') or 'embedder.key'))
    if args.settings_sha256:
        from urllib.parse import urlsplit
        url = urlsplit(args.embedder_url)
        if url.scheme not in ('http', 'https') or not url.hostname or url.username is not None or url.query or url.fragment:
            raise ValueError('请在会话归档 → 设置中保存有效的 Embedding 接口地址。')
        if not Path(args.embedder_key_file).is_file():
            raise ValueError('会话归档设置引用的 Embedding 密钥文件不存在。')
        if type(args.embedding_dims) is not int or args.embedding_dims <= 0:
            raise ValueError('向量维度必须为正整数。')
        if not all(isinstance(x, str) and x.strip() for x in (args.embedder_model, args.llm_provider, args.llm_model)):
            raise ValueError('请填写 Embedding 模型、LLM 渠道和模型。')
        import math
        if type(args.backfill_days) not in (float, int) or not math.isfinite(args.backfill_days) or args.backfill_days < 0:
            raise ValueError('首次回补天数不能为负数。')
    args.native_scene_routing = settings.get('native_scene_routing', False) is True
    args.capture_edit_history = settings.get('capture_edit_history') is True
    return args


def state_path(args, realtime=False):
    return os.path.join(args.state_dir, 'realtime-state.json' if realtime else 'state.json')


def load_state(state_file):
    state = load_json(state_file)
    if state and state.get('schema') != STATE_SCHEMA:
        raise RuntimeError('记忆状态文件格式无效：' + state_file)
    return state


def freeze(args, ksf_home, sessions_root, *, realtime=False):
    os.makedirs(args.state_dir, exist_ok=True)
    state_file = state_path(args, realtime)
    state = load_state(state_file)
    baseline = state is None
    now = datetime.now(timezone.utc)
    start = datetime.fromtimestamp(args.since_ms / 1000, timezone.utc) if realtime and args.since_ms else now
    state = state or {'schema': STATE_SCHEMA, 'baseline_at': start.isoformat(), 'sessions': {}}
    cutoff_ms = (datetime.fromisoformat(state['baseline_at']).timestamp() if realtime
                 else now.timestamp() - args.backfill_days * 86400) * 1000
    manifest = {'frozen_at': now.isoformat(), 'baseline': baseline, 'scanned': 0,
                'sessions': [], 'errors': []}
    workspaces = sorted(os.scandir(sessions_root), key=lambda entry: entry.name) if os.path.isdir(sessions_root) else []
    for workspace in workspaces:
        if not workspace.is_dir():
            continue
        for name in sorted(os.listdir(workspace.path)):
            path = os.path.join(workspace.path, name, 'session.v4.jsonl.zstd')
            if not os.path.isfile(path):
                continue
            manifest['scanned'] += 1
            info = os.stat(path)
            signature = [info.st_size, info.st_mtime_ns]
            entry = state['sessions'].get(name)
            if entry and entry.get('signature') == signature:
                continue
            if realtime and entry is None and info.st_mtime_ns / 1_000_000 < cutoff_ms:
                continue
            try:
                header, title, turns = parse_session(read_events(path))
            except Exception as e:
                manifest['errors'].append({'session': name, 'code': type(e).__name__})
                continue
            last = max([t['turn'] for t in turns], default=0)
            if not eligible(header, ksf_home):
                state['sessions'][name] = {'signature': signature, 'turns_done': None}
                continue
            if entry is None and (baseline or realtime):
                done = max((t['turn'] for t in turns if (t.get('ended_at') or 0) < cutoff_ms), default=0)
                state['sessions'][name] = {'turns_done': done}
            else:
                done = (entry or {}).get('turns_done') or 0
            unconfirmed = set((entry or {}).get('unconfirmed_turns') or [])
            todo = [t for t in turns if t['turn'] > done and t['turn'] not in unconfirmed and not t.get('inherited') and any(m['role'] == 'user' for m in t['messages'])]
            todo = skip_idle(todo, manifest, 'ksfai')
            if not todo:
                updated = {'signature': signature, 'turns_done': max(last, done)}
                if unconfirmed:
                    updated['unconfirmed_turns'] = sorted(unconfirmed)
                state['sessions'][name] = updated
                continue
            # The frozen copy is what every round writes from, so later edits to the session wait for the next run.
            manifest['sessions'].append({'id': name, 'title': title, 'cwd': header.get('cwd'), 'signature': signature,
                                         'last_turn': last, 'turns': todo, 'source': 'ksfai'})
    if not realtime:
        archive_root = getattr(args, 'archive_dir', None) or os.path.join(ksf_home, 'session-archive')
        freeze_archive(state, manifest, archive_root, ksf_home, args.backfill_days)
    save_state(state_file, state)
    os.makedirs(args.work, exist_ok=True)
    save_state(os.path.join(args.work, 'manifest.json'), manifest)
    return {'baseline': baseline, 'scanned': manifest['scanned'], 'sessions': len(manifest['sessions']),
            'turns': sum(len(s['turns']) for s in manifest['sessions']), 'errors': manifest['errors'],
            'skipped': manifest.get('skipped', {}), 'copied': manifest.get('copied', {}),
            'by_source': {source: sum(len(s['turns']) for s in manifest['sessions'] if s.get('source') == source)
                          for source in sorted({s.get('source', 'ksfai') for s in manifest['sessions']})}}


# Only MAF exports are consumed under heron-ai. DSH still uses its native cursor.
ARCHIVE_SOURCES = ('codex', 'claude-code', 'antigravity', 'heron-ai')
ARCHIVE_STATE = 'archive'


def archive_turns(messages):
    """Group archived messages into turns: each user message opens one, assistant messages that follow
    belong to it. Assistant tool footprints become one compact line each, never tool output."""
    turns = []
    for message in messages:
        if message.get('role') == 'user':
            turns.append({'turn': len(turns) + 1, 'messages': [], 'ended_at': 0,
                          'branch': branch_name(message.get('git_branch'))})
        if not turns:
            continue  # Assistant text before the first user request has no question to attach to.
        text = message.get('text') or ''
        calls = message.get('tool_calls') or []
        if calls:
            text = (text + '\n' if text else '') + '\n'.join(
                '[tool] ' + c.get('name', '') + (': ' + c['detail'] if c.get('detail') else '')
                + (' [' + c['status'] + ']' if c.get('status') else '') for c in calls)
        if text.strip():
            record = {'role': message['role'], 'content': redact(text)}
            if calls and record['role'] == 'assistant':
                # HY selects Coding only when the turn carries structured tool calls.
                offset = len(turns[-1]['messages'])
                record['tool_calls'] = [
                    {'id': f'archive-{offset}-{index}', 'type': 'function',
                     'function': {'name': redact(call.get('name') or 'tool'), 'arguments': '{}'}}
                    for index, call in enumerate(calls)
                ]
            turns[-1]['messages'].append(record)
        if calls and message.get('role') == 'assistant':
            for call in calls:
                if call.get('status') == 'completed' and isinstance(call.get('applied_patch'), list):
                    turns[-1].setdefault('edits', []).extend(call['applied_patch'])
        at = message.get('at')
        if at:
            turns[-1]['ended_at'] = max(turns[-1]['ended_at'], int(datetime.fromisoformat(at.replace('Z', '+00:00')).timestamp() * 1000))
    return turns


FORK_MIN_CHARS = 12  # shorter requests ("fix it", "continue build") repeat across unrelated sessions


def turn_key(turn):
    """A turn's identity across sessions: the user's own words. A fork copies its parent's history; Claude Code
    keeps the old timestamps, Codex Desktop re-stamps the copy, so time cannot be part of the key. Very short
    requests get no key: they recur naturally and are left to the idle filter."""
    said = INJECTED_BLOCKS.sub('', '\n'.join(m['content'] for m in turn['messages'] if m['role'] == 'user'))
    said = re.sub(r'\s+', ' ', said).strip()
    # Client-generated preambles (instructions, browser state, automation heartbeats, image placeholders) are
    # identical across unrelated sessions; only the user's own request identifies a turn.
    if said.startswith(('# AGENTS.md instructions', '# In app browser', '# Response annotations', '<heartbeat>', '[图片：')):
        return None
    if len(said) < FORK_MIN_CHARS:
        return None
    return hashlib.sha256(said.encode()).hexdigest()[:16]


def skip_copied(turns, archive_state, session_id, manifest, source):
    """Drops turns another session already contributed, and claims the remaining ones for this session."""
    owners = archive_state.setdefault('turn_owners', {})
    kept = []
    for turn in turns:
        key = turn_key(turn)
        if key is not None and owners.setdefault(key, session_id) != session_id:
            copied = manifest.setdefault('copied', {})
            copied[source] = copied.get(source, 0) + 1
            continue
        kept.append(turn)
    return kept


def memory_turns(provider, session):
    messages = session.get('messages') or []
    if provider == 'heron-ai':
        if session.get('source') != 'maf':
            return None
        # A model switch can mark a longer prefix as inherited. Keep original user
        # ordinals stable for checkpoints, HY receipt IDs and archive evidence.
        positions = [i for i, m in enumerate((m for m in messages if m.get('role') == 'user'), 1)
                     if m.get('memory_eligible') is True]
        turns = archive_turns([m for m in messages if m.get('memory_eligible') is True])
        for turn, position in zip(turns, positions, strict=True):
            turn['turn'] = position
        return turns
    return archive_turns(messages)


def freeze_archive(state, manifest, archive_root, ksf_home, backfill_days):
    """Freeze new turns of eligible archive sources. The archive's own version
    fingerprint is the change signal; a session's first appearance follows the same backfill rule as the
    first Heron run, so enabling a source does not bulk-extract its whole history unless asked to."""
    index = load_json(os.path.join(archive_root, 'index.json'))
    if not index or not isinstance(index.get('sessions'), dict):
        return
    archive_state = state.setdefault(ARCHIVE_STATE, {'baseline_at': datetime.now(timezone.utc).isoformat(), 'sessions': {}})
    tracked = archive_state['sessions']
    first_run = not tracked
    # Existing archives already have cursors for other providers when MAF is enabled.
    maf_baseline = archive_state.get('maf_baseline_ms')
    maf_seen = False
    if 'turn_owners' not in archive_state:
        # One-time seed: turns already handled belong to the session that handled them, so a later fork of an
        # old session does not extract its copied history again.
        owners = archive_state['turn_owners'] = {}
        for archive_id, known in sorted(tracked.items()):
            entry = index['sessions'].get(archive_id) or {}
            if not known.get('turns_done') or entry.get('provider') not in ARCHIVE_SOURCES:
                continue
            try:
                old = load_json(os.path.join(archive_root, entry['provider'], archive_id, known['fingerprint'] + '.json'))['sessions'][0]
            except Exception:
                continue
            for turn in memory_turns(entry['provider'], old) or []:
                key = turn_key(turn)
                if turn['turn'] <= known['turns_done'] and key is not None:
                    owners.setdefault(key, archive_id)
    cutoff_ms = (time.time() - backfill_days * 86400) * 1000
    for archive_id, entry in sorted(index['sessions'].items()):
        if entry.get('provider') not in ARCHIVE_SOURCES or not re.fullmatch(r'[a-f0-9]{64}', archive_id):
            continue
        fingerprint = entry.get('fingerprint') or ''
        if not re.fullmatch(r'[a-f0-9]{64}', fingerprint):
            continue
        manifest['scanned'] += 1
        known = tracked.get(archive_id)
        if known and known.get('fingerprint') == fingerprint:
            continue
        path = os.path.join(archive_root, entry['provider'], archive_id, fingerprint + '.json')
        try:
            session = load_json(path)['sessions'][0]
        except Exception as e:
            manifest['errors'].append({'session': archive_id, 'code': type(e).__name__})
            continue
        turns = memory_turns(entry['provider'], session)
        if turns is None:
            continue
        maf = entry['provider'] == 'heron-ai'
        maf_seen |= maf
        last = max([t['turn'] for t in turns], default=0)
        cwd = re.sub(r'^\\\\\?\\', '', session.get('cwd') or '')
        if entry.get('automation') or session.get('automation') or automation_path(cwd, ksf_home):
            tracked[archive_id] = {'fingerprint': fingerprint, 'turns_done': None}
            continue
        if known is not None:
            done = known.get('turns_done') or 0
        elif maf and maf_baseline is not None:
            done = max((t['turn'] for t in turns if t['ended_at'] < maf_baseline), default=0)
        elif not first_run and not maf:
            done = 0  # A session that appeared after this source's baseline is entirely new.
        elif backfill_days <= 0:
            done = last  # Baseline: history before enabling the source is not extracted.
        else:
            done = max([t['turn'] for t in turns if t['ended_at'] < cutoff_ms], default=0)
        unconfirmed = set((known or {}).get('unconfirmed_turns') or [])
        todo = [t for t in turns if t['turn'] > done and t['turn'] not in unconfirmed and any(m['role'] == 'user' for m in t['messages'])
                and any(m['role'] == 'assistant' for m in t['messages'])]
        # The archive marks an unfinished tail; that turn waits for the next archive version.
        if session.get('partial_tail') and todo and todo[-1]['turn'] == last:
            todo = todo[:-1]
        # Turns judged idle still count as handled, so the session moves past them.
        handled = todo[-1]['turn'] if todo else None
        todo = skip_idle(todo, manifest, entry['provider'])
        todo = skip_copied(todo, archive_state, archive_id, manifest, entry['provider'])
        if not todo:
            updated = {'fingerprint': fingerprint,
                       'turns_done': max(done, handled or 0) if session.get('partial_tail') else max(done, last)}
            if unconfirmed:
                updated['unconfirmed_turns'] = sorted(unconfirmed)
            tracked[archive_id] = updated
            continue
        if known is None and (first_run or maf):
            tracked[archive_id] = {'turns_done': done}
        workspace = session.get('workspace') or {}
        root = re.sub(r'^\\\\\?\\', '', workspace.get('primary_root') or cwd)
        manifest['sessions'].append({
            'id': archive_id, 'title': session.get('title') or '', 'cwd': root,
            'signature': fingerprint, 'last_turn': handled, 'turns': todo,
            'source': entry['provider'], 'archive': True, 'workspace': workspace})
    if maf_seen and maf_baseline is None:
        archive_state['maf_baseline_ms'] = cutoff_ms



def describe(client, kind, memory_id, ops, variant='coding'):
    """The memory as the report shows it: what it is about and the text that was stored."""
    try:
        m = client.get(memory_id, kind=kind, variant=variant) or {}
    except Exception:
        m = {}
    op = next((str(o.get(k)) for o in ops if isinstance(o, dict) and memory_id in map(str, o.values())
               for k in ('op', 'event', 'action', 'type') if o.get(k)), '')
    text = m.get('statement') if kind == 'fact' else m.get('solution') or m.get('content')
    return {'id': memory_id, 'op': op.upper(), 'task': m.get('task') or '', 'text': (text or '')[:600]}


class StoreBusy(RuntimeError):
    pass


class StoreLock:
    """Exclusive while extract or a card edit writes the store; released by the OS if the process dies."""

    def __init__(self, state_dir, wait):
        import msvcrt
        self.file = open(os.path.join(state_dir, 'writing.lock'), 'a+')
        for attempt in range(600 if wait else 1):
            try:
                self.file.seek(0)
                msvcrt.locking(self.file.fileno(), msvcrt.LK_NBLCK, 1)
                return
            except OSError:
                if wait:
                    time.sleep(1)
        self.file.close()
        self.file.close()
        raise StoreBusy('记忆写入正在运行，请稍后再改记忆卡。')

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        import msvcrt
        self.file.seek(0)
        msvcrt.locking(self.file.fileno(), msvcrt.LK_UNLCK, 1)
        self.file.close()


def open_client(args, llm_url, llm_key='loopback'):
    os.environ.update({
        'MEMORY_DATA_DIR': os.path.join(args.state_dir, 'data'),
        'MEMORY_LLM_BASE_URL': llm_url, 'MEMORY_LLM_API_KEY': llm_key, 'MEMORY_LLM_MODEL': args.llm_model,
        'MEMORY_LLM_MAX_TOKENS': '4096', 'MEMORY_LLM_TIMEOUT': '600', 'MEMORY_LANGUAGE': 'zh',
        'MEMORY_EMBEDDER_BASE_URL': args.embedder_url.rstrip('/').removesuffix('/embeddings'), 'MEMORY_EMBEDDER_MODEL': args.embedder_model,
        'ANONYMIZED_TELEMETRY': 'False', 'MEMORY_PIPELINE_TRACE_ENABLED': 'false',
        'MEMORY_PIPELINE_LOG_ENABLED': 'false', 'MEMORY_CODING_CHAIN_BLOCK_ENABLED': 'false', 'MEMORY_SEARCH_DEDUP_ENABLED': 'false',
        'MEMORY_RECALL_ACCESS_TRACKING': 'false', 'MEMORY_HISTORY_RECORD_SEARCHES': 'false',
        'MEMORY_EMBEDDER_API_KEY': Path(args.embedder_key_file).read_text(encoding='utf-8-sig').strip(),
        'MEMORY_EMBEDDING_DIMS': str(args.embedding_dims)})
    from hy_memory import HyMemoryClient
    return HyMemoryClient(mode='pro')


def archive_session_id(session):
    """Canonical session_id matching index.json, write_outcomes receipts, and chat recall."""
    if session.get('archive'):
        return session['id']
    home = os.environ.get('DSH_HOME') or os.path.join(
        os.environ.get('KSF_STATE_DIR') or os.path.join(os.path.expanduser('~'), '.ksf'), 'dsh')
    return hashlib.sha256(json.dumps(['heron-ai', os.path.abspath(home), session['id']],
                                     separators=(',', ':'), ensure_ascii=False).encode()).hexdigest()


def card_provenance(session, turn):
    """Evidence and source workspace a new card keeps. Archive sessions use their archive id, which
    session_archive_preview accepts; native Heron sessions use the archive id derived the same way
    the archive reader does, so drill-down works for both."""
    archive_id = archive_session_id(session)
    if session.get('archive'):
        provider, workspace = session['source'], session.get('workspace') or {}
    else:
        provider, workspace = 'heron-ai', {}
    user = next((m['content'] for m in turn['messages'] if m['role'] == 'user'), '')
    evidence = {'ref': f'{provider}:{archive_id[:12]}#{turn["turn"]}', 'provider': provider, 'session_id': archive_id,
                'workspace_id': workspace.get('id') or '', 'title': session.get('title') or '',
                'at': datetime.fromtimestamp(turn['ended_at'] / 1000, timezone.utc).isoformat() if turn.get('ended_at') else '',
                'role': 'user', 'text': user[:300]}
    extra = {'evidence': [evidence], 'source_date': evidence['at'][:10]}
    if workspace.get('id'):
        extra['source_workspaces'] = [{k: workspace.get(k) for k in ('id', 'native_id', 'name', 'primary_root', 'roots', 'origin')}]
        extra['workspace_name'] = workspace.get('name') or ''
    return extra


def extract_workspace_key(cwd):
    if not cwd:
        return ''
    cwd = cwd.replace('\\', '/')
    if cwd[:8].lower() == '//?/unc/':
        cwd = '//' + cwd[8:]
    elif cwd.startswith('//?/'):
        cwd = cwd[4:]
    normalize = ntpath.normpath if ntpath.splitdrive(cwd)[0] else posixpath.normpath
    return root_key(normalize(cwd)) or '/'


def save_extracted_provenance(file, card_ids, extra):
    # A card updated in place keeps earlier evidence, including any manual metadata.
    metadata = load_json(file, {})
    for card_id in card_ids:
        current = metadata.setdefault(card_id, {})
        known = {json.dumps(e, sort_keys=True, ensure_ascii=False) for e in current.get('evidence', [])}
        current['evidence'] = current.get('evidence', []) + [
            e for e in extra['evidence'] if json.dumps(e, sort_keys=True, ensure_ascii=False) not in known]
        for k in ('source_date', 'workspace_name', 'source_workspaces'):
            if k in extra and not current.get(k):
                current[k] = extra[k]
    save_state(file, metadata)


def branch_name(value):
    if not isinstance(value, str) or not value or len(value) > 200:
        return None
    if (value in ('HEAD', '(detached)') or re.search(r'[\s\x00-\x1f\x7f~^:?*\[\\]', value)
            or '..' in value or '@{' in value or any(not x or x.startswith('.') or x.endswith('.lock')
                                                    for x in value.split('/'))):
        return None
    return value


def receipt_summary(result, durable=None):
    scene = result.get('variant') or result.get('scene') or ''
    ids = list(dict.fromkeys(i for field in ('fact_ids', 'experience_ids', 'memory_ids')
                             for i in (result.get(field) or []) if isinstance(i, str)))
    raw_code = result.get('agent_error_code') or result.get('error_code') or ''
    code = str(raw_code) if re.fullmatch(r'[A-Za-z0-9_-]{1,80}', str(raw_code)) else ''
    rollback = result.get('l1_rollback') or {}
    unsafe = (result.get('partial_agent_persist') or result.get('l1_rollback_failed') or
              rollback.get('retry_safe') is False)
    if durable not in (None, 'succeeded', 'failed') or unsafe or code in (
            'write_outcome_unconfirmed', 'write_outcome_unknown', 'write_outcome_not_terminal'):
        status = 'unconfirmed'
    elif durable == 'failed' or result.get('success') is not True:
        status = 'retry_pending'
    elif ids:
        status = 'stored'
    else:
        status = 'no_new_memory'
    return {'status': status, 'scene': scene, 'code': code, 'ids': ids}


def edit_owner(user, workspace, branch, source, path):
    return 'archive-v1:' + hashlib.sha256(json.dumps([user, workspace, branch, source, path]).encode()).hexdigest()


def edit_store_path():
    return Path(os.environ['MEMORY_DATA_DIR']) / 'data' / 'hy_code_chain'


def applied_diff(edits):
    """Serialize confirmed, bounded MAF patch hunks for HyCodeMem; never infer edits from chat text."""
    out, size = [], 0
    for edit in edits[:32]:
        if not isinstance(edit, dict):
            continue
        path = edit.get('path')
        if (not isinstance(path, str) or len(path) > 240 or
                not re.fullmatch(r'[A-Za-z0-9_./-]+', path) or
                any(part in ('', '.', '..') or part.startswith('.') and part.lower() != '.github' for part in path.split('/'))):
            continue
        lines, old, new = (edit.get(k) for k in ('lines', 'old_start', 'new_start'))
        if (type(old) is not int or type(new) is not int or not (0 <= old <= 10000000 and 0 <= new <= 10000000)
                or not isinstance(lines, list) or not (0 < len(lines) <= 120) or
                not all(isinstance(line, str) and 0 < len(line) <= 1000 and line[0] in ' +-' and
                        not any(ch in line for ch in '\r\n\0') and redact(line) == line for line in lines) or
                not any(line[0] in '+-' for line in lines)):
            continue
        n_old = sum(line[0] != '+' for line in lines)
        n_new = sum(line[0] != '-' for line in lines)
        diff = (f'diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n'
                f'@@ -{old},{n_old} +{new},{n_new} @@\n' + '\n'.join(lines) + '\n')
        size += len(diff)
        if size > 12000:
            break
        out.append(diff)
    return out


def observe_edits(session, turn, user, workspace, source):
    branch = branch_name(turn.get('branch'))
    if not branch or not workspace or not turn.get('edits'):
        return
    from hy_memory.coding.chain_store import HyCodeMem
    by_file = {}
    for hunk in applied_diff(turn['edits']):
        path = hunk.split('\n', 1)[0].split(' b/', 1)[1]
        by_file.setdefault(path, []).append(hunk)
    # SDK merges hunks with the same user label. Use only a durable turn identity here.
    label = 'Archive edit ' + hashlib.sha256(json.dumps([session['id'], turn['turn']]).encode()).hexdigest()[:16]
    for file, hunks in by_file.items():
        owner = edit_owner(user, workspace, branch, source, file)
        with closing(HyCodeMem(str(edit_store_path()), owner=owner)) as store:
            if not store.db.execute('SELECT 1 FROM round JOIN thread ON thread.id=round.thread_id '
                                    'WHERE thread.owner=? AND round.said=? LIMIT 1', (owner, label)).fetchone():
                store.observe(f'user: {label}\n[tool:applied_patch]\n' + ''.join(hunks), meta={'branch': branch})


def native_edit_history(user, workspace, branch, source, fact, query):
    path = edit_store_path()
    if not (path / 'hy_code.db').is_file():
        return ''
    from hy_memory.coding.chain_store import HyCodeMem
    # HY may fall back to unrelated files if a branch hit is broad. Key the native
    # owner's evidence by exact file too, so even fallback cannot cross scope.
    files = dict.fromkeys(f.replace('\\', '/') for f in (fact.get('files') or []) if isinstance(f, str))
    rendered = []
    for file in list(files)[:8]:
        owner = edit_owner(user, workspace, branch, source, file)
        with closing(HyCodeMem(str(path), owner=owner)) as store:
            block, _ = store.decorate([{**fact, 'files': [file], 'branch': branch}], instruction=query)
            if block:
                rendered.append(block)
            if len(rendered) == 2:
                break
    return redact('\n\n'.join(rendered))[:1600]


def add_turn(client, session, turn, user, tracked, workspace_id=None, *, scene='coding'):
    source = session.get('source') or 'ksfai'
    workspace = workspace_id if workspace_id is not None else session.get('cwd')
    options = {'scene': scene, 'user_id': user, 'session_id': archive_session_id(session),
               'workspace_id': workspace, 'source': source, 'branch': branch_name(turn.get('branch')),
               'meta': {'archive_workspace': workspace} if workspace else None,
               'memory_at': datetime.fromtimestamp(turn['ended_at'] / 1000, timezone.utc)}
    if not tracked:
        return client.add(turn['messages'], **options)

    identity = hashlib.sha256(json.dumps([user, source, session['id'], turn['turn']]).encode()).hexdigest()
    attempt = 1
    while True:
        request_id = f'session-archive:{identity}:{attempt}'
        receipt = client.get_write_outcome(request_id)
        if receipt is None:
            return client.add(turn['messages'], request_id=request_id, **options)
        if receipt['status'] == 'succeeded':
            return {**receipt['result'], 'replayed': True}
        if receipt_summary(receipt.get('result') or {}, receipt['status'])['status'] != 'retry_pending':
            # An interrupted SDK call may have changed the store before delivering a receipt.
            return {'success': False, 'error_code': 'write_outcome_unconfirmed', 'request_id': request_id}
        attempt += 1


def extract(args, dsh_home, *, locked=False):
    manifest = load_json(os.path.join(args.work, 'manifest.json'))
    results_file = os.path.join(args.work, 'results.json')
    metadata_file = os.path.join(args.state_dir, 'card-metadata.json')
    state_lock = threading.Lock()  # Covers each JSON read/modify/replace and the shared summary.
    results_pending = False
    user, _ = hy_identity(args.state_dir)
    groups = load_alias_groups(args.state_dir)
    tracked = getattr(args, 'tracked', False)

    def extract_bucket(turns):
        nonlocal results_pending
        for session, t in turns:
            key = f'{session["id"]}#{t["turn"]}'
            log(f'{session.get("title") or session["id"]} · turn {t["turn"]} · 第 {args.round} 轮')
            try:
                workspace = workspace_root(session.get('cwd'), groups) or None
                result = add_turn(client, session, t, user, tracked, workspace,
                                  scene=None if getattr(args, 'native_scene_routing', False) else 'coding')
                receipt = receipt_summary(result)
                variant = result.get('variant') or 'coding'
                if result.get('success') and variant == 'coding' and result.get('scene') != 'chat' and getattr(args, 'capture_edit_history', False):
                    try:
                        observe_edits(session, t, user, workspace, session.get('source') or 'ksfai')
                    except Exception as evidence_error:
                        log(f'edit history unavailable: {type(evidence_error).__name__}')
                if result.get('success'):
                    ops = (result.get('ops') or []) + (result.get('fact_ops') or [])
                    experiences = [describe(client, 'experience', i, ops, variant) for i in dict.fromkeys(result.get('experience_ids') or [])]
                    facts = [describe(client, 'fact', i, ops, variant) for i in dict.fromkeys(result.get('fact_ids') or [])]
                    reused = tracked and result.get('replayed', False)
                    card_ids = {card['id'] for card in experiences + facts if not reused or card['task'] or card['text']}
                    if card_ids:
                        extra = card_provenance(session, t)
                        with state_lock:
                            save_extracted_provenance(metadata_file, card_ids, extra)
                    outcome = {'status': 'written', 'code': '', 'experiences': experiences, 'facts': facts}
                    if reused:
                        outcome['reused'] = True
                else:
                    outcome = {'status': 'unconfirmed' if receipt['status'] == 'unconfirmed' else 'failed',
                               'code': receipt['code'] or 'failed'}
                if result.get('request_id'):
                    outcome['receipt'] = {k: v for k, v in receipt.items() if k != 'ids'}
                    outcome['receipt']['request_id'] = result['request_id']
            except Exception as e:
                outcome = {'status': 'failed', 'code': type(e).__name__}
            status = outcome['status']
            if status in ('failed', 'unconfirmed'):
                log(f'turn {t["turn"]} {status}: {outcome["code"]}')
            with state_lock:
                entry = results['turns'].setdefault(key, {'attempts': 0})
                reused = outcome.get('reused', False)
                entry.update(outcome, round=args.round, attempts=entry['attempts'] + (0 if reused else 1))
                summary['reused' if reused else ('failed' if status == 'unconfirmed' else status)] += 1
                results_pending = True
                try:
                    save_state(results_file, results)
                except OSError as e:
                    log(f'could not save results for {key}: {type(e).__name__}')
                else:
                    results_pending = False

    # Embedded Chroma supports threads in one process. Keep other writers out until the
    # shared client closes, and read the results after acquiring the lock for concurrent runs.
    with (nullcontext() if locked else StoreLock(args.state_dir, wait=True)):
        results = load_json(results_file, {'turns': {}})
        todo = [(s, t) for s in manifest['sessions'] for t in s['turns']
                if results['turns'].get(f'{s["id"]}#{t["turn"]}', {}).get('status') not in ('written', 'unconfirmed')]
        summary = {'round': args.round, 'attempted': len(todo), 'written': 0, 'failed': 0}
        if tracked:
            summary['reused'] = 0
            todo.sort(key=lambda item: (item[1].get('ended_at') or 0, item[0]['id'], item[1]['turn']))
        if not todo:
            return summary
        # Adapter requests have independent handlers. HY schedules add/get on its internal
        # event loop, and its coding store locks SQLite while Chroma handles in-process upserts.
        with (closing(open_adapter(args, dsh_home)) as adapter,
              closing(open_client(args, adapter.url, adapter.token)) as client):
            if args.extract_workers <= 1:
                extract_bucket(todo)
            else:
                buckets = {}
                for session, turn in todo:
                    buckets.setdefault(extract_workspace_key(workspace_root(session.get('cwd'), groups) or session.get('cwd')), []).append((session, turn))
                with ThreadPoolExecutor(max_workers=args.extract_workers) as pool:
                    futures = [pool.submit(extract_bucket, turns) for turns in buckets.values()]
                    for future in futures:
                        future.result()
        if results_pending:
            with state_lock:
                save_state(results_file, results)
    if tracked:
        summary['attempted'] -= summary['reused']
    return summary


def realtime(args, ksf_home, dsh_home):
    args.tracked = True
    os.makedirs(args.state_dir, exist_ok=True)
    try:
        with StoreLock(args.state_dir, wait=False), tempfile.TemporaryDirectory(prefix='session-memory-') as work:
            args.work = work
            frozen = freeze(args, ksf_home, os.path.join(dsh_home, 'sessions'), realtime=True)
            result = extract(args, dsh_home, locked=True)
            commit(args, realtime=True)
            return dict(result, turns=frozen['turns'], scanned=frozen['scanned'], errors=len(frozen['errors']))
    except StoreBusy:
        return {'busy': True, 'written': 0, 'failed': 0, 'turns': 0, 'scanned': 0}


# ---- memory cards -------------------------------------------------------------------------------

CARD_PAGE = 50


def parse_list(text):
    try:
        value = json.loads(text) if isinstance(text, str) and text else text
    except ValueError:
        return []
    return value if isinstance(value, list) else []


def alias_file(state_dir):
    return os.path.join(state_dir, 'workspace-aliases.json')


def load_alias_groups(state_dir):
    """Authoritative roots with the names and paths other sources use for the same workspace."""
    config = load_json(alias_file(state_dir)) or {}
    groups = config.get('groups') if config.get('version') == 1 else None
    result = []
    for group in groups if isinstance(groups, list) else []:
        root = (group.get('root') or '').strip()
        if not root:
            continue
        result.append({'root': root, 'root_key': extract_workspace_key(root),
                       'names': [n.strip().lower() for n in group.get('names') or [] if isinstance(n, str) and n.strip()],
                       'paths': {extract_workspace_key(p) for p in group.get('paths') or [] if isinstance(p, str) and p.strip()}})
    return result


def workspace_root(value, groups):
    """The authoritative root a workspace value belongs to: a path matches by root, a bare name by alias."""
    text = (value or '').strip()
    if not text:
        return ''
    key = root_key(text)
    for group in groups:
        if group['root_key'] == key or key in group['paths']:
            return group['root']
    lower = text.lower()
    for group in groups:
        if lower in group['names']:
            return group['root']
    return key


def hy_identity(state_dir):
    identity = load_json(os.path.join(state_dir, 'hy-identity.json'), {})
    if not identity:
        return os.environ.get('USERNAME', 'user').lower(), []
    user = identity.get('user_id')
    legacy = identity.get('legacy_user_ids', [])
    if not isinstance(user, str) or not user.strip() or not isinstance(legacy, list) or any(
            not isinstance(x, str) or not x.strip() for x in legacy):
        raise ValueError('HY identity configuration is invalid')
    return user, list(dict.fromkeys(x for x in legacy if x != user))


def recall_file(state_dir):
    return os.path.join(state_dir, 'recall-stats.json')


def load_recall(state_dir):
    """Per-card recall counters: how often a card was returned by search, and when last.
    An unreadable file reads as empty: counters are observational and never block reading cards."""
    try:
        stats = load_json(recall_file(state_dir)) or {}
    except OSError:
        return {}
    return stats if isinstance(stats, dict) else {}


RECALL_QUERY_LIMIT = 200      # characters of the query kept per recall event
RECALL_EVENTS_LIMIT = 40      # recent queries kept per card; enough to tell "useful" from "noise"


def record_recall(state_dir, card_ids, query='', ranks=None, source='search'):
    """Observational telemetry for the forgetting policy. Records, per returned card: how often it was
    returned, at what rank, for which queries, and how often it was actually adopted into a conversation.
    Nothing here ever demotes, deletes or reorders a card."""
    if not card_ids:
        return
    stats, now = load_recall(state_dir), datetime.now(timezone.utc).isoformat()
    text = re.sub(r'\s+', ' ', query or '').strip()[:RECALL_QUERY_LIMIT]
    # Browsing the panel without typing anything is exposure, not a recall: nothing to learn from it.
    if source != 'search' and not text:
        return
    for position, card_id in enumerate(card_ids):
        entry = stats.get(card_id) or {'count': 0, 'first_at': now, 'adopted': 0}
        entry['count'] = int(entry.get('count') or 0) + 1
        entry['adopted'] = int(entry.get('adopted') or 0)
        entry['last_at'] = now
        if source == 'search':
            entry['best_rank'] = min(int(entry.get('best_rank') or position + 1), position + 1)
            if text:
                queries = entry.setdefault('queries', [])
                if text not in queries:
                    queries.append(text)
                    del queries[:-RECALL_EVENTS_LIMIT]
        stats[card_id] = entry
    try:
        save_state(recall_file(state_dir), stats)
    except OSError:
        pass  # A missed counter never fails a search.


def record_adoption(state_dir, card_ids):
    """A card was attached to a conversation: the one signal that proves it was actually used."""
    if not card_ids:
        return
    stats, now = load_recall(state_dir), datetime.now(timezone.utc).isoformat()
    for card_id in card_ids:
        entry = stats.get(card_id) or {'count': 0, 'first_at': now}
        entry['count'] = int(entry.get('count') or 0)
        entry['adopted'] = int(entry.get('adopted') or 0) + 1
        entry['last_adopted_at'] = now
        stats[card_id] = entry
    try:
        save_state(recall_file(state_dir), stats)
    except OSError:
        pass


def read_cards(state_dir):
    """Every active card, newest first. Read-only: the panel never writes this file directly."""
    import sqlite3
    path = os.path.join(state_dir, 'data', 'data', 'coding_memory_cv.db')
    if not os.path.exists(path):
        return []
    db = sqlite3.connect('file:' + path.replace('\\', '/') + '?mode=ro', uri=True)
    db.row_factory = sqlite3.Row
    try:
        cards = [{'id': r['experience_id'], 'kind': 'experience', 'task': r['task'] or '', 'text': r['solution'] or '',
                  'workspace': r['workspace_id'] or '', 'session_id': r['session_id'] or '', 'files': parse_list(r['files']),
                  'links': parse_list(r['source_fact_ids']), 'updated_at': r['updated_at'] or r['created_at'] or ''}
                 for r in db.execute('select * from coding_memory_meta')]
        cards += [{'id': r['fact_id'], 'kind': 'fact', 'task': r['subject'] or '', 'text': r['statement'] or '',
                   'workspace': r['workspace_id'] or '', 'session_id': r['session_id'] or '', 'files': parse_list(r['files']),
                   'links': parse_list(r['derived_experience_ids']), 'updated_at': r['created_at'] or ''}
                  for r in db.execute("select * from working_fact where status = 'active'")]
    finally:
        db.close()
    metadata = load_json(os.path.join(state_dir, 'card-metadata.json'), {})
    groups = load_alias_groups(state_dir)
    recall = load_recall(state_dir)
    for card in cards:
        extra = metadata.get(card['id'], {})
        card.update({'category': extra.get('category', 'fact' if card['kind'] == 'fact' else 'lesson'),
                     'workspace_name': extra.get('workspace_name', card['workspace']),
                     'source_date': extra.get('source_date', ''), 'evidence': extra.get('evidence', []),
                     'source_workspaces': extra.get('source_workspaces', [])})
        if 'task' in extra:
            card['task'] = extra['task']
        # The authoritative root of this card: its own path, or the path of the workspace that produced it.
        roots = [w.get('primary_root') for w in card['source_workspaces'] if w.get('primary_root')]
        card['workspace_root'] = workspace_root(roots[0] if roots else card['workspace'], groups)
        hit = recall.get(card['id']) or {}
        card['recall_count'] = int(hit.get('count') or 0)
        card['recall_adopted'] = int(hit.get('adopted') or 0)
        card['last_recalled_at'] = hit.get('last_at') or ''
    return sorted(cards, key=lambda c: str(c['updated_at']), reverse=True)


def card_metadata(state_dir, card_id, changes):
    file = os.path.join(state_dir, 'card-metadata.json')
    values = load_json(file, {})
    values[card_id] = dict(values.get(card_id, {}), **changes)
    save_state(file, values)


async def write_card(client, request, existing=None):
    # HY 2.0's client.add runs extraction/reconciliation. Human-authored flashcards must keep
    # their exact text, so use its coding store API (including embeddings), never raw SQL.
    from hy_memory.coding.types import CodingMemory
    writer = await client._get_coding_writer('coding')
    store = writer.store
    if existing:
        memory = await store.get_by_id(existing['id'])
        if memory is None:
            raise RuntimeError('记忆卡已不存在。')
        task = request.get('task', memory.task)
        workspace = request.get('workspace', memory.workspace_id)
        if workspace != memory.workspace_id:
            # HY's manual edit API keeps ownership/scope fixed. Move by inserting the new
            # scoped card first, then removing the old one; keep its provenance on the new ID.
            from dataclasses import replace
            moved = replace(memory, experience_id=str(uuid.uuid4()), workspace_id=workspace,
                            task=task, solution=request['text'], search_keys=[task, request['text']])
            await store.insert(moved)
            if not await store.delete(memory.experience_id, memory.user_id):
                raise RuntimeError('新工作区卡已保存，旧卡移除失败，请刷新列表。')
            return moved.experience_id
        await store.edit_experience(memory.experience_id, task=task, solution=request['text'],
                                    search_keys=[task, request['text']])
    else:
        memory = CodingMemory(experience_id=str(uuid.uuid4()), user_id=os.environ.get('USERNAME', 'user').lower(),
                              task=request.get('task') or request['text'].split('\n')[0][:80],
                              solution=request['text'], workspace_id=request.get('workspace') or '',
                              files=request.get('files') or [],
                              search_keys=[request.get('task') or '', request['text']], source='flashcard',
                              extraction_source='manual')
        await store.insert(memory)
    return memory.experience_id


def find_cards(state_dir, ids):
    cards = {c['id']: c for c in read_cards(state_dir)}
    missing = [i for i in ids if i not in cards]
    if missing:
        raise RuntimeError('记忆卡不存在或已被删除：' + ', '.join(missing))
    return [cards[i] for i in ids]


async def replace_cards(state_dir, client, chosen, request):
    """Saves one new card from request and then deletes every chosen card. The new card carries the union of
    the old cards' sources, including cross-workspace inputs. The new card is written first, so a failure part
    way never loses content; the error names what is left to delete."""
    replacement = dict(request)
    replacement.setdefault('workspace', chosen[0]['workspace'])
    replacement['files'] = list(dict.fromkeys(file for card in chosen for file in card['files']))
    extra = {'category': request.get('category', chosen[0]['category']),
             'workspace_name': request.get('workspace_name', chosen[0]['workspace_name']),
             'source_date': chosen[0]['source_date'] if len({c['source_date'] for c in chosen}) == 1 else '',
             'evidence': list({json.dumps(e, sort_keys=True, ensure_ascii=False): e for c in chosen for e in c['evidence']}.values()),
             'source_workspaces': list({w['id']: w for c in chosen for w in c['source_workspaces']}.values())}
    try:
        card_id = await write_card(client, replacement)
    except Exception as error:
        raise RuntimeError('新闪卡保存未完成，旧卡尚未删除。请检查本机记忆服务后再重试。') from error
    try:
        card_metadata(state_dir, card_id, extra)
    except Exception as error:
        raise RuntimeError('新卡已保存：' + card_id + '；来源元数据未保存完成，旧卡均未删除。请先读取当前状态，勿重复新建。') from error
    deleted = []
    try:
        writer = await client._get_coding_writer('coding')
        for card in chosen:
            if card['kind'] == 'fact':
                success = await writer.store.delete_fact(card['id'])
            else:
                memory = await writer.store.get_by_id(card['id'])
                success = memory is None or await writer.store.delete(card['id'], memory.user_id)
            if not success:
                raise RuntimeError('删除失败：' + card['id'])
            deleted.append(card['id'])
    except Exception as error:
        remaining = [c['id'] for c in chosen if c['id'] not in deleted]
        raise RuntimeError('新卡已保存：' + card_id + '；已删除旧卡 ' + str(len(deleted)) +
                           ' 张。请先读取当前状态，再只删除剩余旧卡，勿重复新建：' + ', '.join(remaining)) from error
    return {'items': find_cards(state_dir, [card_id]), 'deleted': len(deleted)}


def record_edit(state_dir, action, cards):
    with open(os.path.join(state_dir, 'card-edits.jsonl'), 'a', encoding='utf-8') as f:
        for card in cards:
            f.write(json.dumps({'at': datetime.now(timezone.utc).isoformat(), 'action': action, 'before': card},
                               ensure_ascii=False) + '\n')


def root_key(value):
    value = re.sub(r'^\\\\\?\\', '', value or '').replace('\\', '/').rstrip('/')
    return value.lower() if re.match(r'^[a-zA-Z]:|^//', value) else value


def scope_filter(request):
    """The list and search scope: storage kind, category, native workspace, authoritative root and view rules."""
    kind, category, workspace = request.get('kind') or 'all', request.get('category') or '', request.get('workspace') or ''
    root = request.get('workspace_root') or ''
    prefixes = [root_key(value) for value in request.get('view_paths') or []]

    def in_view(card):
        roots = [r for w in card['source_workspaces'] for r in w['roots']] or [card['workspace']]
        return not prefixes or any(root_key(value) == prefix or root_key(value).startswith(prefix + '/')
                                   for value in roots for prefix in prefixes)

    def keep(card):
        return ((kind == 'all' or card['kind'] == kind) and (not category or card['category'] == category)
                and (not root or card.get('workspace_root') == root)
                and (not workspace or any(w['id'] == workspace for w in card['source_workspaces'])
                     or (not card['source_workspaces'] and card['workspace'] == workspace))
                and in_view(card))
    return keep


SEARCH_POOL = 50  # Dense candidates taken from hy-memory before fusion.
RRF_K = 60        # Standard reciprocal-rank constant; ranks, not raw scores, are fused.
_IDENT = re.compile(r'[A-Za-z0-9_][A-Za-z0-9_.+\-:/\\#]*[A-Za-z0-9_]|[A-Za-z0-9_]')
_SUB = re.compile(r'[a-z]+|\d+')
_CJK_RUN = re.compile(r'[\u4e00-\u9fff]+')


def lexical_tokens(text):
    """Whole identifiers (paths, error codes, symbols) plus their lowercase parts, and jieba words for CJK.
    Keeping `0x80070057` or `NU1008` whole is what dense embeddings miss."""
    low = (text or '').lower()
    tokens = []
    for ident in _IDENT.findall(low):
        tokens.append(ident)
        parts = _SUB.findall(ident)
        if len(parts) > 1:
            tokens.extend(parts)
    runs = _CJK_RUN.findall(low)
    if runs:
        import jieba
        for run in runs:
            tokens.extend(word for word in jieba.lcut(run) if word.strip())
    return tokens


def lexical_ranking(query, cards):
    """BM25Plus over every in-scope card; only cards sharing at least one query token are ranked."""
    from rank_bm25 import BM25Plus
    terms = lexical_tokens(query)
    if not terms or not cards:
        return []
    corpus = [lexical_tokens(c['task'] + '\n' + c['text'] + '\n' + ' '.join(c['files'])) for c in cards]
    wanted = set(terms)
    scores = BM25Plus(corpus).get_scores(terms)
    hits = [(scores[i], c['id']) for i, c in enumerate(cards) if wanted.intersection(corpus[i])]
    return [card_id for _, card_id in sorted(hits, key=lambda hit: -hit[0])]


def fuse_recall(dense, lexical):
    """Fuse independent rankings; no comparison of raw cosine and BM25 scores."""
    fused = {}
    for order in (sorted(dense, key=lambda card_id: -dense[card_id]), lexical):
        for rank, card_id in enumerate(order, 1):
            fused[card_id] = fused.get(card_id, 0.0) + 1.0 / (RRF_K + rank)
    return sorted(fused, key=lambda card_id: -fused[card_id]), fused


def search_cards(args, request):
    """Hybrid recall: hy-memory's dense coding search (cosine over the stored 2560-d vectors) fused by
    reciprocal rank with a BM25 channel over every in-scope card. hy-memory's own lexical step only nudges
    facts already in its dense pool, so exact identifiers that embed poorly need this separate channel.
    The archive scope (category, native workspace, overlapping views) applies to both lists before fusion."""
    query = (request.get('query') or '').strip()
    if not query:
        raise RuntimeError('请提供检索内容。')
    limit = max(1, min(int(request.get('limit') or 10), 20))
    keep = scope_filter(request)
    scoped = [c for c in read_cards(args.state_dir) if keep(c)]
    cards = {c['id']: c for c in scoped}
    errors = []
    dense = {}
    client = open_client(args, 'http://127.0.0.1:9/v1')  # Explicit scene: hy-memory routes without an LLM call.
    try:
        result = client.search(query=query, scene='coding', user_ids=[os.environ.get('USERNAME', 'user').lower()],
                               limit=SEARCH_POOL, min_score=float(request.get('min_score') or 0.3))
        for hit in (result.get('experiences') or []) + (result.get('facts') or []):
            card_id = hit.get('experience_id') or hit.get('fact_id')
            if card_id in cards:
                dense[card_id] = max(dense.get(card_id, 0.0), float(hit.get('score') or 0))
        errors += [str(e)[:200] for e in (result.get('errors') or [])]
    except Exception as e:
        # The lexical channel still answers when the embedding service is unreachable.
        errors.append('向量检索不可用：' + type(e).__name__)
    finally:
        client.close()
    lexical_order = lexical_ranking(query, scoped)
    ranking, fused = fuse_recall(dense, lexical_order)
    lexical_rank = {card_id: rank for rank, card_id in enumerate(lexical_order, 1)}
    items = [dict(cards[card_id], score=round(fused[card_id], 5),
                  match={'dense': round(dense[card_id], 4) if card_id in dense else None,
                         'lexical_rank': lexical_rank.get(card_id)})
             for card_id in ranking[:limit]]
    # Counted after the answer is built: a recall is a card this search actually returned, at this rank.
    record_recall(args.state_dir, [item['id'] for item in items], query=query)
    return {'query': query, 'total': len(items), 'items': items, 'errors': errors}


def merge_prompt(cards):
    kind = '经验' if cards[0]['kind'] == 'experience' else '事实'
    body = '\n\n'.join(f'【{i + 1}】主题：{c["task"]}\n内容：{c["text"]}' for i, c in enumerate(cards))
    return [{'role': 'system', 'content': '你在整理编程助手的长期记忆卡。把几张讲同一件事的' + kind + '卡合并成一张：'
             '保留所有不重复的具体信息（路径、命令、结论、取舍），去掉重复，冲突时保留更新、更具体的说法。'
             '只输出 JSON：{"task": "一句话主题", "text": "合并后的正文"}。'},
            {'role': 'user', 'content': body}]


CARD_SORTS = ('updated_desc', 'updated_asc', 'source_desc', 'source_asc')


def sort_cards(cards, order):
    """Orders cards for the panel. Time sorts fall back to the other timestamp so undated cards still rank."""
    if order == 'updated_asc':
        return sorted(cards, key=lambda c: str(c['updated_at']))
    if order == 'source_desc':
        return sorted(cards, key=lambda c: (c['source_date'] or '', str(c['updated_at'])), reverse=True)
    if order == 'source_asc':
        # Undated cards have no conversation date, so they sort first by update time among themselves.
        return sorted(cards, key=lambda c: (bool(c['source_date']), c['source_date'] or '', str(c['updated_at'])))
    return sorted(cards, key=lambda c: str(c['updated_at']), reverse=True)


def cards(args, dsh_home):
    request = json.loads(sys.stdin.buffer.read().decode('utf-8') or '{}')  # Not the console code page.
    action = request.get('action')
    if action == 'list':
        query = (request.get('query') or '').strip().lower()
        offset, limit = int(request.get('offset') or 0), min(int(request.get('limit') or CARD_PAGE), CARD_PAGE)
        everything = read_cards(args.state_dir)
        providers = {'codex': 'Codex', 'claude-code': 'Claude Code', 'antigravity': 'Antigravity', 'heron-ai': 'Heron',
                     'ksfai': 'DSH', 'legacy': '旧目录'}
        workspaces = {w['id']: w['name'] + ' · ' + providers.get(w['id'].split(':')[0], '本机')
                      for c in everything for w in c['source_workspaces']}
        workspaces.update({c['workspace']: c['workspace_name'] for c in everything if c['workspace'] and not c['source_workspaces']})
        # One entry per authoritative root: the names sources used are folded in as aliases.
        roots = {}
        for c in everything:
            entry = roots.setdefault(c['workspace_root'], {'root': c['workspace_root'], 'count': 0, 'names': set(), 'paths': set()})
            entry['count'] += 1
            if c['workspace']:
                entry['paths'].add(c['workspace'])
            for w in c['source_workspaces']:
                if w.get('name'):
                    entry['names'].add(w['name'])
        keep = scope_filter(request)
        selected = [c for c in everything if keep(c) and (not query or query in (c['task'] + '\n' + c['text']).lower())]
        order = request.get('sort') if request.get('sort') in CARD_SORTS else 'updated_desc'
        selected = sort_cards(selected, order)
        page = selected[offset:offset + limit]
        # Panel browsing counts as exposure, not as a hit: only a typed query is a real recall.
        if query:
            record_recall(args.state_dir, [c['id'] for c in page], query=query, source='list')
        return {'total': len(selected), 'offset': offset, 'next_offset': offset + limit if offset + limit < len(selected) else None,
                'sort': order,
                'workspaces': sorted(workspaces), 'workspace_labels': workspaces, 'views': request.get('views') or [],
                'workspace_roots': [{'root': r['root'], 'count': r['count'], 'names': sorted(r['names']), 'paths': sorted(r['paths'])}
                                    for r in sorted(roots.values(), key=lambda r: -r['count'])],
                'counts': {'experience': sum(c['kind'] == 'experience' for c in everything),
                           'fact': sum(c['kind'] == 'fact' for c in everything)},
                'items': page}
    if action == 'adopt':
        record_adoption(args.state_dir, request.get('ids') or [])
        return {'adopted': len(request.get('ids') or [])}
    if action == 'search':
        return search_cards(args, request)
    ids = request.get('ids') or ([request['id']] if request.get('id') else [])
    if action != 'create' and (not ids or len(ids) != len(set(ids)) or len(ids) > CARD_PAGE):
        raise RuntimeError('请选择 1～50 张不重复的记忆卡。')
    if action == 'get':
        return {'items': find_cards(args.state_dir, ids)}
    if action == 'merge_draft':
        chosen = find_cards(args.state_dir, ids)
        if len(chosen) < 2 or len({c['kind'] for c in chosen}) != 1:
            raise RuntimeError('合并需要至少两张同类记忆卡。')
        adapter = open_adapter(args, dsh_home)
        try:
            reply = adapter.chat({'model': args.llm_model, 'messages': merge_prompt(chosen)})['choices'][0]['message']['content']
        finally:
            adapter.close()
        match = re.search(r'\{[\s\S]*\}', reply or '')
        draft = json.loads(match.group(0)) if match else {}
        return {'kind': chosen[0]['kind'], 'task': str(draft.get('task') or chosen[0]['task']),
                'text': str(draft.get('text') or reply or '')}
    if action not in ('create', 'update', 'delete', 'merge', 'classify', 'replace'):
        raise RuntimeError('未知的记忆卡操作。')
    with StoreLock(args.state_dir, wait=False):
        chosen = find_cards(args.state_dir, ids) if ids else []
        if action == 'classify':
            record_edit(args.state_dir, 'classify', chosen)
            file = os.path.join(args.state_dir, 'card-metadata.json')
            metadata = load_json(file, {})
            for card in chosen:
                metadata.setdefault(card['id'], {})['category'] = request['category']
            save_state(file, metadata)
            return {'items': find_cards(args.state_dir, ids), 'deleted': 0}
        client = open_client(args, 'http://127.0.0.1:9/v1')  # Edits re-embed only; no LLM call is made.
        try:
            if action == 'delete':
                record_edit(args.state_dir, 'delete', chosen)
                for c in chosen:
                    result = client.delete(c['id'], kind=c['kind'], variant='coding')
                    if not result.get('success'):
                        raise RuntimeError('删除失败：' + c['id'])
                return {'deleted': len(chosen)}
            text = (request.get('text') or '').strip()
            if not text:
                raise RuntimeError('记忆正文不能为空。')
            if action == 'create':
                card_id = asyncio.run(write_card(client, request))
                card_metadata(args.state_dir, card_id, {k: request[k] for k in
                    ('category', 'workspace_name', 'source_date', 'evidence', 'source_workspaces') if k in request})
                created = find_cards(args.state_dir, [card_id])
                record_edit(args.state_dir, 'create', created)
                return {'items': created, 'deleted': 0}
            if action == 'replace':
                record_edit(args.state_dir, 'replace', chosen)
                return asyncio.run(replace_cards(args.state_dir, client, chosen, request))
            keep, rest = chosen[0], chosen[1:]
            if action == 'update' and rest:
                raise RuntimeError('一次只能编辑一张记忆卡。')
            if action == 'merge' and (not rest or len({c['kind'] for c in chosen}) != 1):
                raise RuntimeError('合并需要至少两张同类记忆卡。')
            record_edit(args.state_dir, action, chosen)
            card_id = keep['id']
            if keep['kind'] == 'experience':
                card_id = asyncio.run(write_card(client, request, keep))
            else:
                result = client.update(keep['id'], text, kind=keep['kind'], variant='coding')
                if not result.get('success'):
                    raise RuntimeError('保存失败：' + keep['id'])
            extra = {k: keep[k] for k in ('category', 'workspace_name', 'source_date', 'evidence', 'source_workspaces')}
            extra.update({k: request[k] for k in ('category', 'workspace_name', 'task') if k in request})
            if action == 'merge':
                extra['evidence'] = list({json.dumps(e, sort_keys=True, ensure_ascii=False): e
                                         for c in chosen for e in c['evidence']}.values())
                extra['source_workspaces'] = list({w['id']: w for c in chosen for w in c['source_workspaces']}.values())
            card_metadata(args.state_dir, card_id, extra)
            for c in rest:
                client.delete(c['id'], kind=c['kind'], variant='coding')
            return {'items': find_cards(args.state_dir, [card_id]), 'deleted': len(rest)}
        finally:
            client.close()


def commit(args, *, realtime=False):
    manifest = load_json(os.path.join(args.work, 'manifest.json'))
    results = load_json(os.path.join(args.work, 'results.json'), {'turns': {}})
    state_file = state_path(args, realtime)
    state = load_state(state_file)
    pending = 0
    for session in manifest['sessions']:
        if session.get('archive'):
            sessions = state[ARCHIVE_STATE]['sessions']
            signature_key = 'fingerprint'
        else:
            sessions = state['sessions']
            signature_key = 'signature'
        unconfirmed = set((sessions.get(session['id']) or {}).get('unconfirmed_turns') or [])
        retryable = []
        for t in session['turns']:
            status = results['turns'].get(f'{session["id"]}#{t["turn"]}', {}).get('status')
            if status == 'unconfirmed':
                unconfirmed.add(t['turn'])
            elif status != 'written':
                retryable.append(t['turn'])
        pending += len(retryable)
        last_done = session['last_turn']
        if retryable:
            # Later successes are replayable HY receipts. Leave the signature unset so the next
            # scan will still see the first retryable failed turn, even if the source file has not changed.
            last_done = min(retryable) - 1
            updated = {'turns_done': last_done}
        else:
            updated = {signature_key: session['signature'], 'turns_done': last_done}
        if unconfirmed:
            updated['unconfirmed_turns'] = sorted(unconfirmed)
        sessions[session['id']] = updated
    save_state(state_file, state)
    return {'sessions': len(manifest['sessions']), 'pending': pending}


def main():
    p = argparse.ArgumentParser()
    p.add_argument('command', choices=['freeze', 'extract', 'commit', 'realtime', 'cards'])
    add_memory_arguments(p)
    p.add_argument('--work')
    p.add_argument('--round', type=int, default=1)
    p.add_argument('--tracked', action='store_true', help='reuse durable HY receipts across runs')
    p.add_argument('--since-ms', type=int, help='realtime: first activation time as Unix milliseconds')
    p.add_argument('--archive-dir', default=os.environ.get('HERON_AI_SESSION_ARCHIVE_DIR'),
                   help='session-archive output; defaults to ~/.ksf/session-archive')
    try:
        args = resolve_memory_settings(p.parse_args())
    except (OSError, TypeError, ValueError) as error:
        p.error(str(error) if not isinstance(error, (OSError, TypeError)) else '无法读取记忆设置，请检查文件格式和权限。')
    if args.command == 'freeze' and args.archive_dir and not os.path.isabs(args.archive_dir):
        p.error('--archive-dir must be an absolute path')
    # hy-memory logs freely; keep stdout for the single summary line the graph parses.
    stdout, sys.stdout = sys.stdout, sys.stderr

    home = os.path.expanduser('~')
    ksf_home = os.environ.get('KSF_STATE_DIR') or os.path.join(home, '.ksf')
    dsh_home = os.environ.get('DSH_HOME') or os.path.join(ksf_home, 'dsh')
    if args.command == 'freeze':
        summary = freeze(args, ksf_home, os.path.join(dsh_home, 'sessions'))
    elif args.command == 'extract':
        summary = extract(args, dsh_home)
    elif args.command == 'realtime':
        summary = realtime(args, ksf_home, dsh_home)
    elif args.command == 'cards':
        # Refusals are part of the answer, so the caller shows the reason instead of a crash.
        try:
            summary = cards(args, dsh_home)
        except RuntimeError as e:
            summary = {'error': str(e)}
    else:
        summary = commit(args)
    print(json.dumps(summary), file=stdout, flush=True)  # ASCII-escaped: safe under any console code page
    return 0


if __name__ == '__main__':
    sys.exit(main())
