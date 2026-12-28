"""On-demand ranking for native memory_search; the parent owns scope and output projection."""
import json
import math
import os
from pathlib import Path
from contextlib import closing
import sqlite3
import sys
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener
from uuid import NAMESPACE_URL, UUID, uuid5

# -I excludes the executable's own directory; this is the only trusted sibling import.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from worker import SEARCH_POOL, fuse_recall, lexical_ranking

# Initial index window, not a limit on how far a workspace can be searched.
DENSE_INITIAL_WINDOW = 400


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def query_embedding(query, settings, root):
    url = settings['embedder_url'].rstrip('/').removesuffix('/embeddings') + '/embeddings'
    parsed = urlsplit(url)
    if parsed.scheme not in ('http', 'https') or not parsed.hostname or parsed.username is not None or parsed.query or parsed.fragment:
        raise ValueError('Invalid embedding endpoint')
    key = (root / (settings.get('embedder_key_file') or 'embedder.key')).read_text(encoding='utf-8-sig').strip()
    model, dims = settings['embedder_model'], settings['embedding_dims']
    body = json.dumps({'model': model, 'input': [query], 'dimensions': dims}).encode()
    request = Request(url, body, {'Content-Type': 'application/json', 'Authorization': 'Bearer ' + key})
    with build_opener(NoRedirect()).open(request, timeout=2.5) as response:
        vector = json.loads(response.read(512 * 1024))['data'][0]['embedding']
    if len(vector) != dims or not all(type(x) in (int, float) and math.isfinite(x) for x in vector) or not any(vector):
        raise ValueError('Invalid embedding response')
    return vector


def point_id(value):
    # HY 2.x Chroma stores stable UUIDs, not its human-readable node IDs.
    try:
        UUID(value)
        return value
    except ValueError:
        return str(uuid5(NAMESPACE_URL, value))


def points(root, cards):
    """Build the Chroma allow-list before top-k, from cards scoped by the host."""
    experiences, facts = {}, {}
    for card in cards:
        if card['kind'] == 'fact':
            facts[point_id(card['id'])] = card['id']
    ids = [card['id'] for card in cards if card['kind'] == 'experience']
    if ids:
        file = root / 'data' / 'data' / 'coding_memory_cv.db'
        with closing(sqlite3.connect(file.as_uri() + '?mode=ro', uri=True, timeout=1)) as db:
            for start in range(0, len(ids), 400):
                batch = ids[start:start + 400]
                sql = 'SELECT experience_id, search_keys FROM coding_memory_meta WHERE experience_id IN (' + ','.join('?' for _ in batch) + ')'
                for card_id, keys in db.execute(sql, batch):
                    try:
                        count = min(256, 1 + sum(bool(key) for key in json.loads(keys or '[]')))
                    except (ValueError, TypeError):
                        count = 1
                    for index in range(count):
                        experiences[point_id(f'{card_id}:{index}')] = card_id
    return experiences, facts


def scoped_scores(collection, vector, scope):
    # Chroma's ids pre-filter scans each batch. Grow one ranked prefix instead,
    # counting distinct cards because an experience can have multiple search keys.
    count = collection.count()
    window = min(count, max(SEARCH_POOL, DENSE_INITIAL_WINDOW))
    target = min(SEARCH_POOL, len(set(scope.values())))
    scores = {}
    while window:
        hits = collection.query(query_embeddings=[vector],
            where={'$and': [{'status': 'active'}, {'is_latest': True}]},
            n_results=window, include=['distances'])
        distances = hits['distances'][0]
        for pid, distance in zip(hits['ids'][0], distances):
            score = 1.0 - distance
            if score < 0.3:
                return scores
            card_id = scope.get(pid)
            if card_id is not None:
                scores[card_id] = max(scores.get(card_id, 0), score)
        if len(scores) >= target or window >= count or len(distances) < window:
            break
        window = min(count, window * 2)
    return scores


def dense_ranking(root, query, cards):
    vector_dir = root / 'data' / 'data' / 'vector_db'
    if not (vector_dir / 'chroma.sqlite3').is_file():
        return {}
    settings = json.loads((root / 'settings.json').read_text(encoding='utf-8-sig'))
    import chromadb
    from chromadb.config import Settings

    scopes = points(root, cards)
    if not any(scopes):
        return {}
    client = chromadb.PersistentClient(path=str(vector_dir), settings=Settings(anonymized_telemetry=False, migrations='validate'))
    try:
        dims = settings['embedding_dims']
        names = {c.name for c in client.list_collections()}
        names_and_scope = [(f'agent_memories_{kind}_cv_{dims}', scope)
                           for kind, scope in zip(('coding_keys', 'working_facts'), scopes) if scope]
        selected = [(name, scope) for name, scope in names_and_scope if name in names]
        if not selected:
            return {}
        vector = query_embedding(query, settings, root)
        dense = {}
        for name, scope in selected:
            collection = client.get_collection(name, embedding_function=None)
            for card_id, score in scoped_scores(collection, vector, scope).items():
                dense[card_id] = max(dense.get(card_id, 0), score)
        return dict(sorted(dense.items(), key=lambda item: (-item[1], item[0]))[:SEARCH_POOL])
    finally:
        client.close()


def rank(root, request):
    cards, query = request['cards'], request['query']
    lexical = lexical_ranking(query, cards)
    try:
        dense = dense_ranking(root, query, cards)
    except Exception:
        # Queries are never logged. A missing config, unavailable API or incompatible index leaves BM25 usable.
        dense = {}
    ids, _ = fuse_recall(dense, lexical)
    return ids[:request['limit']]


if __name__ == '__main__':
    if len(sys.argv) != 2 or not Path(sys.argv[1]).is_absolute():
        sys.exit(2)
    os.environ['ANONYMIZED_TELEMETRY'] = 'False'
    protocol = sys.stdout
    sys.stdout = sys.stderr
    # Avoid Jieba's on-disk cache in an ordinary tool read.
    import tempfile
    with tempfile.TemporaryDirectory(prefix='session-memory-recall-') as cache:
        import jieba
        jieba.dt.tmp_dir = cache
        print(json.dumps(rank(Path(sys.argv[1]), json.loads(sys.stdin.buffer.read()))), file=protocol)
