"""Host-scoped projection of native Hy-Memory search."""
import argparse
import asyncio
from contextlib import closing
import json
import math
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

sys.path.insert(0, str(Path(__file__).resolve().parent))
from worker import (hy_identity, load_alias_groups, open_client, resolve_memory_settings,
                    StoreBusy, StoreLock, workspace_root)


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def embedding(query, args):
    url = args.embedder_url.rstrip('/').removesuffix('/embeddings') + '/embeddings'
    address = urlsplit(url)
    if address.scheme not in ('http', 'https') or not address.hostname or address.username is not None or address.query or address.fragment:
        raise ValueError('Invalid embedding endpoint')
    dims = args.embedding_dims
    payload = json.dumps({'model':args.embedder_model, 'input':[query], 'dimensions':dims}).encode()
    headers = {'Content-Type':'application/json', 'Authorization':'Bearer '+Path(args.embedder_key_file).read_text(encoding='utf-8-sig').strip()}
    from urllib.error import URLError
    try:
        with build_opener(NoRedirect()).open(Request(url,payload,headers), timeout=3) as response:
            vector = json.loads(response.read(512 * 1024))['data'][0]['embedding']
    except URLError as error:
        if isinstance(error.reason, TimeoutError):
            raise TimeoutError('HY embedding timed out') from None
        raise
    if len(vector) != dims or not all(type(v) in (int, float) and math.isfinite(v) for v in vector) or not any(vector):
        raise ValueError('Invalid embedding response')
    return vector


def namespaces(root, workspace, scene="coding"):
    groups = load_alias_groups(str(root))
    project = workspace_root(workspace, groups) if workspace is not None else None
    user, legacy = hy_identity(str(root))
    path = root/'data'/'data'/('coding_memory_cv.db' if scene == 'coding' else 'coding_memory.db')
    if (workspace is not None and not project) or not path.is_file():
        return []
    with closing(sqlite3.connect(path.as_uri()+'?mode=ro', uri=True, timeout=1)) as db:
        pairs=db.execute('SELECT DISTINCT user_id, workspace_id FROM coding_memory_meta '
                         'UNION SELECT DISTINCT user_id, workspace_id FROM working_fact WHERE status=\'active\'').fetchall()
    return sorted((u, ws) for u, ws in pairs if u in (user,*legacy) and ws and (project is None or workspace_root(ws,groups)==project))


def checkout_branch(workspace):
    # Do not inherit an unrelated GIT_DIR/WORK_TREE from the caller. No Git is fine.
    if not workspace or not Path(workspace).is_dir():
        return None
    try:
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith('GIT_')}
        if not (Path(workspace) / '.git').exists():
            return None  # A parent repo is not necessarily the selected project.
        result = subprocess.run(['git', '-C', workspace, 'symbolic-ref', '--quiet', '--short', 'HEAD'],
                                capture_output=True, encoding='utf-8', errors='strict', timeout=1, env=env)
        from worker import branch_name
        return branch_name(result.stdout.strip()) if result.returncode == 0 else None
    except (OSError, UnicodeError, subprocess.TimeoutExpired):
        return None


def native_hits(client, pairs, query, vector, allowed, limit, *, scene='coding', branch=None,
                history=False, source=None, strict_scope=False):
    pools = ({}, {})

    async def search_all():
        concurrency = asyncio.Semaphore(4)

        async def search(user, workspace):
            async with concurrency:
                out = await client.async_search(query, scene=scene, user_ids=[user], workspace_id=workspace,
                    branch=branch, include_sources=[source] if source else None,
                    query_embedding=vector, limit=max(8, limit))
                if out.get('success') is False or out.get('errors'):
                    raise RuntimeError('HY search failed')
                return out

        return await asyncio.gather(*(search(user, workspace) for user, workspace in pairs))

    for (user, workspace), out in zip(pairs, asyncio.run(search_all()), strict=True):
        for pool, lane, field in zip(pools, ('facts','experiences'), ('fact_id','experience_id')):
            for pos, row in enumerate(out.get(lane) or []):
                key = row.get(field)
                if key not in allowed:
                    continue
                # HY includes SQL NULL in a branch search. Also recheck the eligible ID's
                # scope: linked experiences and fact results don't have identical payloads.
                card = allowed[key]
                if (strict_scope and card.get('branch') and card['branch'] != branch or
                        source and card.get('source') != source):
                    continue
                order = (pos, -float(row.get('score') or 0), key)
                if key not in pool or order < pool[key][0]:
                    pool[key] = (order, row, user, workspace)
    hits = [item for pool in pools for item in sorted(pool.values(), key=lambda x: x[0])][:limit]
    results = []
    for (_, _, key), row, user, workspace in hits:
        hit = {'id': key}
        if history and row.get('fact_id'):
            from worker import redact
            hit['history'] = redact(row.get('fact_chain_summary') or '')[:1000]
            # Native code chains only for confirmed edits in this exact branch and source.
            # Use the host's separately scoped owner; never expose the SDK's automatic
            # fallback across branches, inferred diffs, or other sources.
            scoped_branch = allowed[key].get('branch')
            provider = allowed[key].get('source')
            if scene == 'coding' and scoped_branch and provider and history == 'edits' and (not strict_scope or branch == scoped_branch):
                from worker import native_edit_history
                hit['edits'] = native_edit_history(user, workspace, scoped_branch, provider, row, query)
        results.append(hit)
    return results


def native_ranks(client, pairs, query, vector, allowed, limit):
    return [hit['id'] for hit in native_hits(client, pairs, query, vector, dict.fromkeys(allowed, {}), limit)]


CHAT_LAYERS = ('l2_fact', 'l4_identity')


def chat_search(client, root, request, vector):
    from worker import redact
    users = hy_identity(str(root))
    owners = [users[0], *users[1]]
    sessions = request.get('sessions') or {}
    source = request.get('source')
    if not sessions:
        return []
    out = client.search(request['query'], scene='chat', user_ids=owners,
                        agent_ids=['default_agent'], session_ids=list(sessions), include_sources=[source] if source else None,
                        layers=list(CHAT_LAYERS), query_embedding=vector, limit=max(8, request['limit']))
    if out.get('success') is False or out.get('errors'):
        raise RuntimeError('HY Chat search failed')
    result = []
    groups = load_alias_groups(str(root))
    project = workspace_root(request['workspace'], groups) if request['workspace'] is not None else None
    for hit in (out.get('memories') or {}).get('normal', []):
        if hit.get('layer') not in CHAT_LAYERS or hit.get('user_id') not in owners or not hit.get('memory_id'):
            continue
        row = client.get(hit['memory_id'], kind='chat') or {}
        provider = row.get('source')
        if (row.get('user_id') not in owners or row.get('layer') not in CHAT_LAYERS or
                row.get('status') != 'active' or row.get('is_latest') is False or row.get('superseded_by') or
                provider not in sessions.get(row.get('session_id'), []) or source and provider != source):
            continue
        if project is not None and any(meta.get('archive_workspace') and workspace_root(meta['archive_workspace'], groups) != project
               for meta in (row.get('meta') or []) if isinstance(meta, dict)):
            continue
        summary = redact(row.get('content') or '')[:640].strip()
        if summary:
            result.append({'id': hit['memory_id'], 'summary': summary, 'source': provider,
                           'session': row['session_id']})
    return result[:request['limit']]


def search_status(root, request, hits):
    # Only compare receipts from the explicitly selected source conversation.
    if not request.get('receipt_session'):
        return None
    return receipt_status(root, request['receipt_session'], request['scene'], {hit['id'] for hit in hits})


def receipt_status(root, session, scene=None, hit_ids=None):
    # A read-only projection of the durable SDK receipts; not another queue or a card count.
    from worker import receipt_summary
    users = hy_identity(str(root))
    path = root/'data'/'data'/'cache.db'
    if not path.is_file():
        return None
    with closing(sqlite3.connect(path.as_uri()+'?mode=ro', uri=True, timeout=1)) as db:
        if not db.execute("SELECT 1 FROM sqlite_master WHERE name='write_outcomes'").fetchone():
            return None
        owners = [users[0], *users[1]]
        marks = ','.join('?' for _ in owners)
        rows = db.execute(f"SELECT request_id,status,result_json FROM write_outcomes WHERE session_id=? "
                          f"AND user_id IN ({marks}) AND operation='add' ORDER BY created_at DESC, rowid DESC LIMIT 1",
                          [session, *owners]).fetchall()
    if not rows:
        return None
    request_id, status, payload = rows[0]
    try:
        raw = json.loads(payload) if payload else {}
    except ValueError:
        raw = {}
    if not isinstance(raw, dict):
        raw = {}
    info = receipt_summary(raw, status)
    memories = set(info.pop('ids'))
    if hit_ids is not None and info['status'] == 'stored':
        info['status'] = ('different_scene' if info['scene'] and scene != info['scene'] else
                          'recalled' if hit_ids & memories else 'stored_not_recalled')
    return dict(info, request_id=request_id)


def main(root, request):
    scene = request['scene']
    if scene not in ('coding', 'working', 'chat'):
        raise ValueError('Unsupported HY scene')
    pairs = namespaces(root, request['workspace'], scene) if scene != 'chat' else []
    allowed = request.get('cards') or {}
    can_search = (request.get('sessions') if scene == 'chat' else pairs and allowed)
    hits = []
    if can_search:
        parser = argparse.ArgumentParser()
        from worker import add_memory_arguments
        add_memory_arguments(parser)
        args = resolve_memory_settings(parser.parse_args(['--state-dir', str(root)]))
        vector = embedding(request['query'], args)
        # Readers and writer share the same local Chroma lock.
        with StoreLock(str(root), wait=False), closing(open_client(args, 'http://127.0.0.1:9/v1')) as client:
            if scene == 'chat':
                hits = chat_search(client, root, request, vector)
            else:
                branch = checkout_branch(request['workspace']) if request.get('strict_scope') else None
                hits = native_hits(client, pairs, request['query'], vector, allowed, request['limit'],
                                   scene=scene, branch=branch, history=request.get('history'),
                                   source=request.get('source'), strict_scope=request.get('strict_scope', False))
    return {'hits': hits, 'receipt': search_status(root, request, hits)}


if __name__ == '__main__':
    if len(sys.argv) != 2 or not Path(sys.argv[1]).is_absolute():
        sys.exit(2)
    protocol = sys.stdout
    sys.stdout = sys.stderr
    try:
        print(json.dumps(main(Path(sys.argv[1]), json.loads(sys.stdin.buffer.read()))), file=protocol)
    except StoreBusy:
        sys.exit(3)
    except TimeoutError:
        sys.exit(4)
    except (ValueError, OSError, sqlite3.Error, KeyError, RuntimeError):
        sys.exit(1)
