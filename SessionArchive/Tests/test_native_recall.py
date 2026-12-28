import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

RECALL = Path(__file__).resolve().parents[1] / 'Source' / 'SessionMemory' / 'recall.py'


class NativeRecallTests(unittest.TestCase):
    # Anchor: Source/SessionArchive/README.md#memory-recall
    def test_hybrid_uses_existing_vectors_with_scope_and_falls_back_to_bm25(self):
        import chromadb
        from chromadb.config import Settings
        from uuid import NAMESPACE_URL, uuid5

        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            data = root / 'data' / 'data'
            data.mkdir(parents=True)
            db = sqlite3.connect(data / 'coding_memory_cv.db')
            db.executescript("CREATE TABLE coding_memory_meta (experience_id TEXT,search_keys TEXT);"
                             "INSERT INTO coding_memory_meta VALUES ('meaning','[]'),('aspect','[\"extra\"]');")
            db.close()
            vectors = data / 'vector_db'
            client = chromadb.PersistentClient(path=str(vectors), settings=Settings(anonymized_telemetry=False))
            exp = client.create_collection('agent_memories_coding_keys_cv_3', metadata={'hnsw:space':'cosine'}, embedding_function=None)
            facts = client.create_collection('agent_memories_working_facts_cv_3', metadata={'hnsw:space':'cosine'}, embedding_function=None)
            def pid(value):
                return str(uuid5(NAMESPACE_URL, value))
            meta = {'status':'active', 'is_latest':True}
            exp.add(ids=[pid('meaning:0'), pid('aspect:0'), pid('aspect:1'), pid('private:0')],
                    embeddings=[[1,.1,0],[0,1,0],[1,.3,0],[1,0,0]], metadatas=[meta]*4)
            # Higher-ranked points from another workspace must not crowd out scoped cards.
            exp.add(ids=[pid(f'outside:{i}') for i in range(420)],
                    embeddings=[[1, i / 10000, 0] for i in range(420)], metadatas=[meta]*420)
            facts.add(ids=[pid('identifier')], embeddings=[[1,.2,0]], metadatas=[meta])
            client.close()

            requests = []
            class Embedding(BaseHTTPRequestHandler):
                def log_message(self, *args):
                    pass

                def do_POST(self):
                    requests.append((self.path, json.loads(self.rfile.read(int(self.headers['Content-Length'])))))
                    self.send_response(200 if len(requests) == 1 else 503)
                    self.end_headers()
                    if len(requests) == 1:
                        self.wfile.write(b'{"data":[{"embedding":[1,0,0]}]}')

            (root / 'embedder.key').write_text('fixture-only')
            with ThreadingHTTPServer(('127.0.0.1', 0), Embedding) as server:
                thread = threading.Thread(target=server.serve_forever, daemon=True)
                thread.start()
                (root / 'settings.json').write_text(json.dumps({'embedder_url':f'http://127.0.0.1:{server.server_port}/v1',
                    'embedding_dims':3, 'embedder_model':'fixture'}))
                payload = json.dumps({'query':'NU1008 starter', 'limit':8, 'cards':[
                    {'id':'meaning','kind':'experience','task':'Package management','text':'Change centralized pins','files':[]},
                    {'id':'aspect','kind':'experience','task':'IDE tool','text':'Restore project','files':[]},
                    {'id':'identifier','kind':'fact','task':'Fix NU1008','text':'Use props','files':[]}]})
                def run():
                    output = subprocess.run([sys.executable, '-I', '-B', str(RECALL), str(root)], input=payload,
                                            capture_output=True, text=True, timeout=20, check=True)
                    return json.loads(output.stdout)
                before = hashlib.sha256((data / 'coding_memory_cv.db').read_bytes()).digest()
                try:
                    self.assertEqual(run(), ['identifier','meaning','aspect'])
                    self.assertEqual(run(), ['identifier'])
                finally:
                    server.shutdown()
                    thread.join()
                self.assertEqual(requests[0], ('/v1/embeddings', {'model':'fixture','input':['NU1008 starter'],'dimensions':3}))
                self.assertEqual(len(requests), 2)
                self.assertEqual(hashlib.sha256((data / 'coding_memory_cv.db').read_bytes()).digest(), before)
                self.assertFalse((root / 'recall-stats.json').exists())
