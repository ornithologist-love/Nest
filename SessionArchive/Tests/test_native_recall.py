"""Anchor: Source/SessionArchive/README.md#memory-recall"""
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'Source'/'SessionMemory'))
from recall import namespaces,native_ranks


class HYRecall(unittest.TestCase):
    def test_only_explicit_project_paths_and_owner_ids_are_eligible(self):
        with tempfile.TemporaryDirectory() as d:
            root=Path(d)
            dbpath=root/'data/data/coding_memory_cv.db'; dbpath.parent.mkdir(parents=True)
            current=str(root/'current'); old=str(root/'previous'); other=str(root/'other')
            (root/'hy-identity.json').write_text(json.dumps({'user_id':'stable','legacy_user_ids':['legacy']}),encoding='utf8')
            (root/'workspace-aliases.json').write_text(json.dumps({'version':1,'groups':[{'root':current,'paths':[old]}]}),encoding='utf8')
            with sqlite3.connect(dbpath) as db:
                db.executescript('CREATE TABLE coding_memory_meta(user_id,workspace_id);CREATE TABLE working_fact(user_id,workspace_id,status)')
                db.executemany('INSERT INTO coding_memory_meta VALUES (?,?)',[('stable',current),('legacy',old),('unrelated',old),('stable',other)])
                db.execute('INSERT INTO working_fact VALUES (?,?,?)',('legacy',current,'superseded'))
            db.close()
            self.assertEqual(namespaces(root,old),[('legacy',old),('stable',current)])
            self.assertEqual(namespaces(root,other),[('stable',other)])
            self.assertEqual(namespaces(root,str(root/'moved')),[])

    def test_only_host_allowed_ids_return_and_current_fact_precedes_experience(self):
        class Native:
            async def async_search(self, query, **kw):
                self.call=(query,kw)
                return {'facts':[{'fact_id':'outside','score':1},{'fact_id':'current','score':.4}],
                        'experiences':[{'experience_id':'experience','score':.9}]}
        sdk=Native()
        actual=native_ranks(sdk,[('subject','workspace')],'question',[1],{'current','experience'},5)
        self.assertEqual(actual,['current','experience'])
        self.assertEqual(sdk.call[1]['scene'],'coding')
        self.assertEqual(sdk.call[1]['workspace_id'],'workspace')
        self.assertEqual(sdk.call[1]['user_ids'],['subject'])
        self.assertEqual(sdk.call[1]['query_embedding'],[1])

    def test_branch_and_source_scope_and_history_projection(self):
        from recall import native_hits
        class Native:
            async def async_search(self, query, **kw):
                self.kw = kw
                return {'facts': [{'fact_id': key, 'fact_chain_summary': 'older decision',
                                   'details': 'raw evidence', 'score': .9} for key in ('feature', 'wrong-source', 'old-no-branch', 'main')]}
        cards = {'feature': {'branch': 'feature/pear', 'source': 'codex'}, 'wrong-source': {'source': 'other'},
                 'main': {'branch': 'master', 'source': 'codex'}, 'old-no-branch': {'source': 'codex'}}
        client = Native()
        kwargs = dict(scene='working', branch='master', source='codex', strict_scope=True)
        result = native_hits(client, [('user','root')], 'orchard', [1], cards, 5, **kwargs)
        self.assertEqual(result, [{'id': 'old-no-branch'}, {'id': 'main'}])
        self.assertEqual((client.kw['scene'], client.kw['branch'], client.kw['include_sources']), ('working', 'master', ['codex']))
        result = native_hits(client, [('user','root')], 'orchard', [1], cards, 5, history='summary', **kwargs)
        self.assertEqual(result[0], {'id':'old-no-branch', 'history':'older decision'})
        kwargs['branch'] = None
        self.assertEqual(native_hits(client, [('user','root')], 'orchard', [1], cards, 5, **kwargs), [{'id':'old-no-branch'}])

    def test_chat_is_rechecked_by_allowed_session_owner_source_and_derived_layer(self):
        from recall import chat_search
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root/'hy-identity.json').write_text('{"user_id":"stable"}', encoding='utf8')
            workspace = str(root/'project')
            base = dict(layer='l2_fact', status='active', user_id='stable', is_latest=True,
                        session_id='local', source='codex', content='orchard preference')
            rows = dict(ok=base, outside=dict(base, session_id='elsewhere'), raw=dict(base, layer='l1_raw'),
                        owner=dict(base,user_id='other'), stale=dict(base,status='shadow'), source=dict(base,source='untrusted'),
                        merged=dict(base,meta=[{'archive_workspace':str(root/'other')}]))
            class Native:
                def search(self, query, **kw):
                    self.kw = kw
                    return {'memories': {'normal': [dict(memory_id=key, user_id='stable', layer='l2_fact') for key in rows]}}
                def get(self, key, **kw):
                    return rows[key]
            sdk = Native()
            self.assertEqual(chat_search(sdk, root, {'query':'orchard', 'workspace':workspace,
                               'sessions':{'local':['codex']}, 'limit':8}, [1]),
                             [{'id':'ok','summary':'orchard preference','source':'codex','session':'local'}])
            self.assertEqual((sdk.kw['scene'], sdk.kw['session_ids'], sdk.kw['agent_ids']), ('chat',['local'],['default_agent']))

    def test_receipt_is_not_a_guess_from_rank_or_count(self):
        from recall import receipt_status
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root/'hy-identity.json').write_text('{"user_id":"stable"}', encoding='utf8')
            path = root/'data/data/cache.db'
            path.parent.mkdir(parents=True)
            with closing(sqlite3.connect(path)) as db, db:
                db.execute('CREATE TABLE write_outcomes(request_id, status, result_json, session_id, user_id, operation, created_at)')
                fixture = [('stored','succeeded',{'success':True,'variant':'working','fact_ids':['fact']}),
                           ('empty','succeeded',{'success':True,'scene':'chat','memory_id':'raw-only'}),
                           ('failed','failed',{'success':False,'agent_error_code':'RECONCILE_FAILED'}),
                           ('unknown','failed',{'success':False,'l1_rollback':{'retry_safe':False}})]
                db.executemany("INSERT INTO write_outcomes VALUES (?, ?, ?, ?, 'stable','add','1')",
                               [(name,status,json.dumps(result),name) for name,status,result in fixture])
                db.execute("INSERT INTO write_outcomes VALUES ('in_flight', 'running', NULL, 'in_flight', 'stable', 'add', '1')")
            self.assertEqual(receipt_status(root,'stored','working',set())['status'], 'stored_not_recalled')
            self.assertEqual(receipt_status(root,'stored','working',{'fact'})['status'], 'recalled')
            self.assertEqual(receipt_status(root,'stored','coding',set())['status'], 'different_scene')
            self.assertEqual(receipt_status(root,'empty')['status'], 'no_new_memory')
            self.assertEqual(receipt_status(root,'failed')['status'], 'retry_pending')
            self.assertEqual(receipt_status(root,'unknown')['status'], 'unconfirmed')
            self.assertEqual(receipt_status(root,'in_flight')['status'], 'unconfirmed')
            self.assertIsNone(receipt_status(root,'absent'))

    def test_applied_edits_use_hy_and_never_cross_branch_source_or_file(self):
        import os
        from unittest.mock import patch
        from worker import observe_edits, native_edit_history
        try:
            import hy_memory
        except ImportError:
            self.skipTest('requires installed Hy-Memory')
        with tempfile.TemporaryDirectory() as d, patch.dict(os.environ, {'MEMORY_DATA_DIR':d}):
            def capture(n, branch, source, file, value):
                observe_edits({'id':'session'}, {'turn':n, 'branch':branch, 'edits':[
                    {'path':file, 'old_start':1, 'new_start':1, 'lines':['-old','+'+value]}]}, 'user', 'root', source)
            capture(1,'master','heron-ai','fruit.py','retainedPear')
            capture(1,'master','heron-ai','fruit.py','retainedPear')  # receipt reuse
            capture(2,'experiment','heron-ai','fruit.py','otherBranch')
            capture(3,'master','other','fruit.py','otherSource')
            capture(4,'master','heron-ai','other.py','otherFile')
            capture(5,'master','heron-ai','fruit.py','password=secretFixture')
            fact = {'statement':'current fruit', 'files':['fruit.py']}
            output = native_edit_history('user','root','master','heron-ai',fact,'change to retainedPear')
            self.assertIn('retainedPear', output)
            self.assertNotRegex(output, 'otherBranch|otherSource|otherFile|secretFixture')
            dbpath = Path(d)/'data/hy_code_chain/hy_code.db'
            with closing(sqlite3.connect(dbpath)) as db:
                self.assertEqual(db.execute('SELECT COUNT(*) FROM round').fetchone()[0],4)
