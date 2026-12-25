"""Keep the cards worker's imports warm and serve one request at a time over NDJSON."""

import argparse
from contextlib import ExitStack
import importlib.util
import io
import json
import os
from pathlib import Path
import sys
import traceback


def load_worker():
    source = Path(__file__).with_name('worker.py')
    spec = importlib.util.spec_from_file_location('worker', source)
    worker = importlib.util.module_from_spec(spec)
    # Read source directly: Python's timestamp-based bytecode can miss a same-second edit.
    exec(compile(source.read_bytes(), str(source), 'exec'), worker.__dict__)
    return worker


def list_review_queue(worker, state_dir):
    # A concurrent decision can be saving this same queue. Filter stale suggestions in memory.
    queue = worker.load_queue(state_dir)['items']
    current = {card['id']: card for card in worker.read_cards(state_dir)}
    order = {'conflict': 0, 'merge': 1, 'drop': 2}
    items = sorted((item for item in queue.values() if worker.fresh(item, current)),
                   key=lambda item: (order[item['type']], item['created_at']))
    return {'items': items, 'counts': {kind: sum(item['type'] == kind for item in items) for kind in order},
            'removed_stale': len(queue) - len(items)}


def handle_cards(worker, chromadb, args, dsh_home, request):
    if request.get('action') == 'queue_list':
        return list_review_queue(worker, args.state_dir)

    # HyMemoryClient.close() drops its Chroma references without closing Chroma's cached system.
    # Release each persistent client so the next request opens the current on-disk vector index.
    open_chroma = chromadb.PersistentClient
    stdin = sys.stdin
    with ExitStack() as clients, io.TextIOWrapper(io.BytesIO(json.dumps(request).encode('ascii'))) as request_file:
        def persistent_client(*args, **kwargs):
            client = open_chroma(*args, **kwargs)
            clients.callback(client.close)
            return client

        chromadb.PersistentClient = persistent_client
        sys.stdin = request_file
        try:
            return worker.cards(args, dsh_home)
        finally:
            sys.stdin = stdin
            chromadb.PersistentClient = open_chroma


def serve(protocol):
    worker = load_worker()
    parser = argparse.ArgumentParser()
    worker.add_memory_arguments(parser)
    args = worker.resolve_memory_settings(parser.parse_args())
    import chromadb
    import hy_memory
    import jieba
    import rank_bm25
    jieba.initialize()

    dsh_home = os.path.expanduser('~/.ksf/dsh')
    for line in sys.stdin.buffer:
        request_id = None
        try:
            message = json.loads(line)
            request_id = message['id']
            if type(request_id) is not int or not isinstance(message['request'], dict):
                request_id = None
                raise RuntimeError('记忆卡请求格式无效。')
            result = handle_cards(worker, chromadb, args, dsh_home, message['request'])
            reply = json.dumps({'id': request_id, 'result': result}, ensure_ascii=True, allow_nan=False)
        except RuntimeError as error:
            reply = json.dumps({'id': request_id, 'error': str(error), 'status': 409}, ensure_ascii=True)
        except Exception:
            traceback.print_exc()
            reply = json.dumps({'id': request_id, 'error': '记忆卡操作失败，请重试。', 'status': 500}, ensure_ascii=True)
        protocol.write(reply + '\n')
        protocol.flush()


if __name__ == '__main__':
    with os.fdopen(os.dup(sys.stdout.fileno()), 'w', encoding='ascii', newline='\n') as protocol:
        # Redirect the descriptor as well as Python's stream for native library output.
        os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
        sys.stdout = sys.stderr
        serve(protocol)
