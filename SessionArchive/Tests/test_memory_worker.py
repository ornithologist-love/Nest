"""Anchor: Source/SessionArchive/README.md

Memory freeze reads Codex / Claude Code / Antigravity turns from the session-archive output: the archive
fingerprint is the change signal, a source's first run respects the backfill window, automation sessions
under ~/.ksf are skipped, unfinished tails wait, and tool footprints reach the extractor as one line each.
Search fuses dense and lexical rankings and keeps exact identifiers whole.
Run: <session-memory venv>/python -m unittest Tests/test_memory_worker.py
"""
import argparse, hashlib, importlib.util, json, os, sys, tempfile, threading, time, unittest
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location('worker', os.path.join(HERE, '..', 'Source', 'SessionMemory', 'worker.py'))
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


def memory_args(root, *flags):
    parser = argparse.ArgumentParser()
    worker.add_memory_arguments(parser)
    return worker.resolve_memory_settings(parser.parse_args(['--state-dir', str(root), *flags]))


class MemorySettingsTest(unittest.TestCase):
    def test_settings_and_explicit_cli_precedence(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            worker.save_state(str(root / 'Input.json'), {'with': [{'embedder_url': 'http://vectors.invalid/v1'}]})
            worker.save_state(str(root / 'settings.json'), {
                'embedder_url': 'http://canonical.invalid/v1', 'embedder_model': 'vector-fixture', 'embedding_dims': 12,
                'llm_provider': 'fixture-provider', 'llm_model': 'chat-fixture', 'llm_reasoning_effort': 'low',
                'extract_workers': 5,
            })
            args = memory_args(root)
            self.assertEqual((args.embedder_url, args.embedder_model, args.embedding_dims),
                             ('http://canonical.invalid/v1', 'vector-fixture', 12))
            self.assertEqual((args.llm_provider, args.llm_model, args.llm_reasoning_effort),
                             ('fixture-provider', 'chat-fixture', 'low'))
            self.assertEqual(args.extract_workers, 5)
            args = memory_args(root, '--extract-workers', '2',
                               '--llm-model', 'cli-model', '--embedding-dims', '16')
            self.assertEqual((args.extract_workers, args.llm_provider, args.llm_model,
                              args.llm_reasoning_effort, args.embedding_dims),
                             (2, 'fixture-provider', 'cli-model', 'low', 16))

    # Anchor: Source/SessionArchive/README.md#memory-settings
    def test_scheduled_run_reads_only_saved_configuration_and_rejects_drift(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            legacy = root / 'Input.json'
            settings = root / 'settings.json'
            legacy.write_text('{"with":[{"embedder_url":"https://legacy.invalid/v1"}]}', encoding='utf-8')
            self.assertEqual(memory_args(root).embedder_url, 'https://legacy.invalid/v1')
            (root / 'fixture.key').touch()
            settings.write_text(json.dumps({'embedder_url': 'https://configured.invalid/v1',
                'embedding_dims': 12, 'embedder_key_file': 'fixture.key', 'llm_model': 'configured-llm',
                'backfill_days': 2}), encoding='utf-8')
            signature = hashlib.sha256(settings.read_bytes()).hexdigest()
            args = memory_args(root, '--settings-sha256', signature, '--llm-model', 'ignore-cli',
                               '--embedding-dims', '42', '--backfill-days', '9')
            self.assertEqual((args.embedder_url, args.llm_model, args.embedding_dims, args.backfill_days),
                             ('https://configured.invalid/v1', 'configured-llm', 12, 2))
            self.assertEqual(args.embedder_key_file, str(root / 'fixture.key'))
            settings.write_text('{}', encoding='utf-8')
            with self.assertRaises(ValueError):
                memory_args(root, '--settings-sha256', signature)
            settings.unlink()
            with self.assertRaises(FileNotFoundError):
                memory_args(root, '--settings-sha256', signature)

    def test_maf_synthesis_has_no_tools_and_preserves_the_selected_route(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            binary = root / 'maf' / ('KsfAI.exe' if os.name == 'nt' else 'Heron.AI.MAF.dll')
            binary.parent.mkdir()
            binary.touch()
            args = memory_args(root, '--llm-provider', 'fixture-provider', '--llm-model', 'fixture-model',
                               '--llm-reasoning-effort', 'low')
            messages = [{'role': 'system', 'content': 'Only fruit.'}, {'role': 'user', 'content': 'Apple'}]

            def run(command, cwd, **kwargs):
                self.assertIn('--automation', command)
                request = json.loads((Path(cwd) / 'request.json').read_text(encoding='utf-8'))
                self.assertEqual((request['provider'], request['model'], request['thoughtLevel']),
                                 ('fixture-provider', 'fixture-model', 'low'))
                self.assertEqual((request['access'], request['synthesisOnly'], request['tools'], request['skills'], request['mcp']),
                                 ('none', True, [], [], []))
                self.assertEqual((Path(cwd) / 'instructions.md').read_text(encoding='utf-8'), 'Only fruit.')
                self.assertEqual(json.loads((Path(cwd) / 'evidence.json').read_text(encoding='utf-8')), messages[1:])
                (Path(cwd) / 'result.md').write_text('Pear', encoding='utf-8')
                return SimpleNamespace(returncode=0)

            env = {'KSF_AI_HOST_ROOT': directory, 'KSF_STATE_DIR': directory, 'LOCALAPPDATA': directory}
            with patch.dict(os.environ, env), patch.object(worker.subprocess, 'run', side_effect=run) as invoke:
                adapter = worker.open_adapter(args, directory)
                try:
                    self.assertEqual(adapter.chat({'messages': messages})['choices'][0]['message']['content'], 'Pear')
                    with self.assertRaises(ValueError):
                        adapter.chat({'messages': messages, 'tools': [{}]})
                    invoke.assert_called_once()
                finally:
                    adapter.close()


ARCHIVE_ID = 'a' * 64
FINGERPRINT = 'b' * 64


def iso(days_ago):
    return datetime.fromtimestamp(time.time() - days_ago * 86400, timezone.utc).isoformat().replace('+00:00', 'Z')


def write_archive(root, messages, cwd='E:\\DemoWorkspace', partial=False, provider='codex', fingerprint=FINGERPRINT):
    os.makedirs(os.path.join(root, provider, ARCHIVE_ID), exist_ok=True)
    session = {'provider': provider, 'source_id': 'src-1', 'title': 'fix pipeline', 'cwd': cwd, 'partial_tail': partial,
               'workspace': {'id': provider + ':ws', 'native_id': 'p', 'name': 'DemoWorkspace', 'primary_root': cwd, 'roots': [cwd], 'origin': 'native'},
               'messages': messages}
    with open(os.path.join(root, provider, ARCHIVE_ID, fingerprint + '.json'), 'w', encoding='utf-8') as f:
        json.dump({'sessions': [session]}, f)
    with open(os.path.join(root, 'index.json'), 'w', encoding='utf-8') as f:
        json.dump({'schema': 'session-archive/index-v1', 'sessions': {
            ARCHIVE_ID: {'provider': provider, 'source_id': 'src-1', 'fingerprint': fingerprint}}}, f)


def conversation(days_ago):
    return [
        {'role': 'user', 'at': iso(days_ago), 'text': 'P4 submit fails with api_key=sk-proj-abcdefghijklmnopqrstuvwx'},
        {'role': 'assistant', 'at': iso(days_ago), 'phase': 'progress', 'text': '',
         'tool_calls': [{'name': 'run_command', 'detail': 'p4 opened -a //depot/x', 'status': 'exit 1'}]},
        {'role': 'assistant', 'at': iso(days_ago), 'text': 'Another client holds an exclusive lock.'},
    ]


class FreezeArchiveTest(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp()
        self.ksf_home = os.path.join(self.root, 'home', '.ksf')

    def freeze(self, state, backfill_days):
        manifest = {'scanned': 0, 'sessions': [], 'errors': []}
        worker.freeze_archive(state, manifest, self.root, self.ksf_home, backfill_days)
        return manifest

    def test_first_run_respects_backfill_and_tool_footprints_stay_one_line(self):
        write_archive(self.root, conversation(days_ago=2))
        self.assertEqual(self.freeze({'sessions': {}}, backfill_days=0)['sessions'], [])
        manifest = self.freeze({'sessions': {}}, backfill_days=7)
        [session] = manifest['sessions']
        self.assertEqual((session['source'], session['archive'], session['cwd']), ('codex', True, 'E:\\DemoWorkspace'))
        [turn] = session['turns']
        text = '\n'.join(m['content'] for m in turn['messages'])
        self.assertIn('[tool] run_command: p4 opened -a //depot/x [exit 1]', text)
        self.assertIn('run_command', [c['function']['name'] for m in turn['messages'] for c in m.get('tool_calls', [])])
        self.assertNotIn('sk-proj-', text)

    def test_unchanged_fingerprint_is_skipped_and_new_turns_continue(self):
        write_archive(self.root, conversation(days_ago=1))
        state = {'sessions': {}}
        self.freeze(state, backfill_days=7)
        state['archive']['sessions'][ARCHIVE_ID] = {'fingerprint': FINGERPRINT, 'turns_done': 1}
        self.assertEqual(self.freeze(state, backfill_days=7)['sessions'], [])
        write_archive(self.root, conversation(1) + [{'role': 'user', 'at': iso(0), 'text': 'and now?'},
                                                     {'role': 'assistant', 'at': iso(0), 'text': 'fixed'}], fingerprint='c' * 64)
        [session] = self.freeze(state, backfill_days=7)['sessions']
        self.assertEqual([t['turn'] for t in session['turns']], [2])

    def test_automation_sessions_are_skipped_and_partial_tails_wait(self):
        self.assertFalse(worker.eligible({'cwd': r'D:\Orchard\script-runs\apples'}, self.ksf_home))
        self.assertTrue(worker.eligible({'cwd': r'D:\Orchard\script-runs-notes'}, self.ksf_home))
        write_archive(self.root, conversation(1), cwd='\\\\?\\' + os.path.join(self.ksf_home, 'chats', 'x'))
        state = {'sessions': {}}
        self.assertEqual(self.freeze(state, backfill_days=7)['sessions'], [])
        self.assertIsNone(state['archive']['sessions'][ARCHIVE_ID]['turns_done'])
        write_archive(self.root, conversation(1), partial=True, fingerprint='d' * 64)
        self.assertEqual(self.freeze({'sessions': {}}, backfill_days=7)['sessions'], [])

    def test_heron_copies_in_the_archive_are_left_to_the_native_reader(self):
        write_archive(self.root, conversation(1), provider='heron-ai')
        self.assertEqual(self.freeze({'sessions': {}}, backfill_days=7)['sessions'], [])


class SubstanceTest(unittest.TestCase):
    """Turns where the user only waved the agent on are not extracted but still count as handled;
    corrections and questions count however short."""

    def turn(self, n, text):
        return {'turn': n, 'ended_at': 0, 'messages': [{'role': 'user', 'content': text}, {'role': 'assistant', 'content': 'done'}]}

    def test_acknowledgements_and_injected_blocks_are_idle(self):
        idle = ['继续', '好的 开始实施吧', 'ok go ahead', '<turn_aborted>The user interrupted</turn_aborted>',
                '<command-name>/compact</command-name>', '可以 你来做']
        steering = ['不对 停掉', '为什么？', '改成 local', 'P4 submit fails with exclusive lock', '弱智', '说人话']
        self.assertEqual([t for t in idle if worker.substantive(self.turn(1, t))], [])
        self.assertEqual([t for t in steering if not worker.substantive(self.turn(1, t))], [])

    def test_idle_turns_are_counted_and_the_session_moves_past_them(self):
        root = tempfile.mkdtemp()
        messages = []
        for text in ('P4 submit fails with exclusive lock', '继续'):
            messages += [{'role': 'user', 'at': iso(1), 'text': text}, {'role': 'assistant', 'at': iso(1), 'text': 'ok'}]
        write_archive(root, messages)
        state, manifest = {'sessions': {}}, {'scanned': 0, 'sessions': [], 'errors': []}
        worker.freeze_archive(state, manifest, root, os.path.join(root, '.ksf'), backfill_days=7)
        [session] = manifest['sessions']
        self.assertEqual(([t['turn'] for t in session['turns']], session['last_turn']), ([1], 2))
        self.assertEqual(manifest['skipped'], {'codex': 1})


class ForkTest(unittest.TestCase):
    """A fork starts with its parent's turns copied in; only the turns after the seed are its own."""

    def test_turns_before_the_inherited_seed_are_marked(self):
        def turn(n, text):
            return [{'type': 'turn/start', 'data': {'turn': n}},
                    {'type': 'user/message', 'data': {'source': {'kind': 'user'}, 'content': [{'type': 'text', 'text': text}]}},
                    {'type': 'turn/end', 'time': 1, 'data': {'turn': n}}]
        events = ([{'type': 'session', 'cwd': 'E:\\DemoWorkspace'}] + turn(1, 'parent question') + turn(2, 'parent follow-up')
                  + [{'type': 'session/end-seed', 'data': {'inherited': True}}] + turn(3, 'fork question'))
        _, _, turns = worker.parse_session(events)
        self.assertEqual([bool(t.get('inherited')) for t in turns], [True, True, False])

    def test_archived_fork_does_not_extract_the_parent_turns_again(self):
        def turns(*texts):
            return [{'turn': n, 'ended_at': 1000 + n, 'messages': [{'role': 'user', 'content': t}]} for n, t in enumerate(texts, 1)]
        state, manifest = {}, {}
        parent = worker.skip_copied(turns('a question about P4 locks', 'b follow-up on the lock owner'), state, 'parent', manifest, 'codex')
        # Codex Desktop re-stamps the copied history, so the fork's copies carry new times.
        fork = [dict(t, ended_at=t['ended_at'] + 99999) for t in turns('a question about P4 locks', 'b follow-up on the lock owner')]
        fork.append({'turn': 3, 'ended_at': 200000, 'messages': [{'role': 'user', 'content': 'fork question going elsewhere'}]})
        self.assertEqual(len(parent), 2)
        self.assertEqual([t['turn'] for t in worker.skip_copied(fork, state, 'fork', manifest, 'codex')], [3])
        self.assertEqual(manifest['copied'], {'codex': 2})
        # The parent re-reading its own turns is not a copy; short requests recur naturally and are never matched.
        self.assertEqual(len(worker.skip_copied(turns('a question about P4 locks'), state, 'parent', manifest, 'codex')), 1)
        self.assertEqual(len(worker.skip_copied(turns('修一下'), state, 'other', manifest, 'codex')), 1)
        self.assertEqual(len(worker.skip_copied(turns('修一下'), state, 'third', manifest, 'codex')), 1)


class ExtractTest(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.results = self.root / 'results.json'
        self.metadata = self.root / 'card-metadata.json'

    def session(self, sid, cwd, *turns):
        return {'id': sid, 'title': sid, 'cwd': cwd, 'archive': True, 'source': 'mock', 'turns': [
            {'turn': n, 'ended_at': 1000 * n, 'messages': [{'role': 'user', 'content': f'{sid}-{n}'}]}
            for n in turns]}

    def extract(self, sessions, add, workers=3, round_number=1):
        (self.root / 'manifest.json').write_text(json.dumps({'sessions': sessions}), encoding='utf-8')
        args = SimpleNamespace(work=str(self.root), state_dir=str(self.root), extract_workers=workers,
                               round=round_number)
        client = Mock(add=Mock(side_effect=add), get=Mock(return_value={}))
        with patch.object(worker, 'open_adapter'), \
             patch.object(worker, 'open_client', return_value=client) as open_client:
            summary = worker.extract(args, '')
        open_client.assert_called_once()
        client.close.assert_called_once()
        return summary

    def test_normalized_workspace_and_empty_workspace_turns_stay_serial(self):
        intervals = {}
        times_lock = threading.Lock()

        def add(messages, **kwargs):
            start = time.monotonic_ns()
            time.sleep(0.02)
            with times_lock:
                intervals[messages[0]['content']] = (start, time.monotonic_ns())
            return {'success': True}

        sessions = [self.session('first', r'\\?\R:\Orchard\.\North', 1, 2),
                    self.session('second', 'r:/orchard/north/', 1),
                    self.session('empty', '', 1), self.session('missing', None, 1)]
        del sessions[-1]['cwd']
        summary = self.extract(sessions, add)
        self.assertEqual(summary, {'round': 1, 'attempted': 5, 'written': 5, 'failed': 0})
        for earlier, later in [('first-1', 'first-2'), ('first-2', 'second-1'), ('empty-1', 'missing-1')]:
            self.assertLessEqual(intervals[earlier][1], intervals[later][0])

    def test_distinct_workspaces_overlap_through_the_shared_client(self):
        concurrent_adds = threading.Barrier(3, timeout=5)
        sessions = [self.session('red', '/orchard/red', 1), self.session('root', '/', 1), self.session('empty', '', 1)]

        def add(messages, **kwargs):
            concurrent_adds.wait()
            return {'success': True}

        summary = self.extract(sessions, add)
        self.assertEqual(summary, {'round': 1, 'attempted': 3, 'written': 3, 'failed': 0})

    def test_serial_mode_preserves_manifest_order(self):
        sessions = [self.session('red-one', '/orchard/red', 1), self.session('blue', '/orchard/blue', 1),
                    self.session('red-two', '/orchard/red', 1)]
        caller = threading.get_ident()
        for workers in (1, 0, -1):
            with self.subTest(workers=workers):
                self.results.unlink(missing_ok=True)
                calls = []

                def add(messages, *, session_id, **kwargs):
                    calls.append((session_id, threading.get_ident()))
                    return {'success': True}

                self.extract(sessions, add, workers=workers)
                self.assertEqual(calls, [(s['id'], caller) for s in sessions])

    def test_failed_turn_is_retried_without_losing_results_or_provenance(self):
        earlier = {'status': 'written', 'attempts': 1, 'round': 1}
        old_evidence = {'ref': 'mock:earlier'}
        self.results.write_text(json.dumps({'turns': {'red#1': earlier}}), encoding='utf-8')
        self.metadata.write_text(json.dumps({'shared': {'evidence': [old_evidence], 'category': 'lesson'},
                                             'other': {'task': 'unchanged seed'}}), encoding='utf-8')
        sessions = [self.session('red', '/orchard/red', 1, 2, 3), self.session('blue', '/orchard/blue', 1),
                    self.session('green', '/orchard/green', 1)]
        concurrent_adds = threading.Barrier(3, timeout=5)
        seen = []
        seen_lock = threading.Lock()

        def add(messages, **kwargs):
            name = messages[0]['content']
            with seen_lock:
                seen.append(name)
            if name != 'red-3':
                concurrent_adds.wait()
            if name == 'red-2':
                raise ValueError('mock extraction failure')
            return {'success': True, 'experience_ids': ['shared'], 'fact_ids': [name]}

        summary = self.extract(sessions, add)
        self.assertEqual(summary, {'round': 1, 'attempted': 4, 'written': 3, 'failed': 1})
        self.assertCountEqual(seen, ['red-2', 'red-3', 'blue-1', 'green-1'])
        written = json.loads(self.results.read_text(encoding='utf-8'))['turns']
        self.assertEqual(written.pop('red#1'), earlier)
        self.assertEqual(written.pop('red#2'), {'attempts': 1, 'status': 'failed', 'round': 1, 'code': 'ValueError'})
        self.assertEqual({k: v['status'] for k, v in written.items()}, dict.fromkeys(['red#3', 'blue#1', 'green#1'], 'written'))
        metadata = json.loads(self.metadata.read_text(encoding='utf-8'))
        self.assertEqual(set(metadata), {'shared', 'red-3', 'blue-1', 'green-1', 'other'})
        self.assertCountEqual(metadata['shared']['evidence'], [old_evidence] + [
            metadata[name]['evidence'][0] for name in ('red-3', 'blue-1', 'green-1')])
        self.assertEqual(metadata['shared']['category'], 'lesson')
        self.assertEqual(metadata['other'], {'task': 'unchanged seed'})

        retry = Mock(return_value={'success': True, 'experience_ids': ['shared']})
        self.assertEqual(self.extract(sessions, retry, round_number=2),
                         {'round': 2, 'attempted': 1, 'written': 1, 'failed': 0})
        retry.assert_called_once()
        self.assertEqual(retry.call_args.args[0][0]['content'], 'red-2')
        written_after_retry = json.loads(self.results.read_text(encoding='utf-8'))['turns']
        self.assertEqual(written_after_retry['red#2']['attempts'], 2)
        self.assertEqual(written_after_retry['red#2']['status'], 'written')
        self.assertEqual({k: written_after_retry[k] for k in written}, written)
        evidence = json.loads(self.metadata.read_text(encoding='utf-8'))['shared']['evidence']
        self.assertEqual(evidence[:-1], metadata['shared']['evidence'])
        self.assertEqual(evidence[-1]['text'], 'red-2')
        self.assertEqual(list(self.root.glob('*.tmp')), [])

    def test_retry_across_runs_keeps_pending_turn_and_reuses_success(self):
        # Incremental sync and backfill (Source/SessionArchive/README.md)
        session = dict(self.session('orchard', '/fictional/orchard', 1, 2), archive=False, signature=[10, 20], last_turn=2)
        worker.save_state(str(self.root / 'state.json'), {'schema': worker.STATE_SCHEMA, 'sessions': {}})
        receipts, requests = {}, []

        def add(messages, *, request_id, **_):
            self.assertNotIn(request_id, receipts)
            text = messages[0]['content']
            failed = text == 'orchard-1' and text not in requests
            requests.append(text)
            result = {'success': not failed}
            receipts[request_id] = {'status': 'succeeded' if result['success'] else 'failed', 'result': result}
            return result

        client = Mock(add=Mock(side_effect=add), get_write_outcome=Mock(side_effect=receipts.get))
        with patch.object(worker, 'open_adapter'), \
             patch.object(worker, 'open_client', return_value=client):
            for run in ('first', 'next'):
                work = self.root / run
                work.mkdir()
                worker.save_state(str(work / 'manifest.json'), {'sessions': [session]})
                args = SimpleNamespace(work=str(work), state_dir=str(self.root), extract_workers=1,
                                       round=1, tracked=True)
                stats = worker.extract(args, '')
                progress = worker.commit(args)
                state = worker.load_state(str(self.root / 'state.json'))['sessions']['orchard']
                if run == 'first':
                    self.assertEqual(stats['failed'], progress['pending'])
                    self.assertEqual(state, {'turns_done': 0})
                else:
                    self.assertEqual(stats['reused'], 1)
                    self.assertEqual(progress['pending'], 0)
                    self.assertEqual(state['turns_done'], session['last_turn'])
        self.assertEqual(requests, ['orchard-1', 'orchard-2', 'orchard-1'])

    def test_native_session_uses_archive_id_and_unconfirmed_turn_advances_cursor(self):
        session = dict(self.session('native-dsh-1', '/fictional/orchard', 1, 2), archive=False, signature=[10, 20], last_turn=2)
        worker.save_state(str(self.root / 'state.json'), {'schema': worker.STATE_SCHEMA, 'sessions': {}})
        seen_session_ids = []

        def add(messages, *, session_id, **_):
            seen_session_ids.append(session_id)
            if messages[0]['content'] == 'native-dsh-1-1':
                return {'success': False, 'l1_rollback': {'retry_safe': False}}
            return {'success': True}

        client = Mock(add=Mock(side_effect=add), get_write_outcome=Mock(return_value=None))
        work = self.root / 'unconfirmed'
        work.mkdir()
        worker.save_state(str(work / 'manifest.json'), {'sessions': [session]})
        args = SimpleNamespace(work=str(work), state_dir=str(self.root), extract_workers=1,
                               round=1, tracked=True)
        with patch.object(worker, 'open_adapter'), \
             patch.object(worker, 'open_client', return_value=client):
            worker.extract(args, '')
            progress = worker.commit(args)
        expected_id = worker.archive_session_id(session)
        self.assertEqual(seen_session_ids, [expected_id, expected_id])
        self.assertNotEqual(expected_id, 'native-dsh-1')
        self.assertEqual(progress['pending'], 0)
        saved = worker.load_state(str(self.root / 'state.json'))['sessions']['native-dsh-1']
        self.assertEqual(saved, {'signature': [10, 20], 'turns_done': 2, 'unconfirmed_turns': [1]})


class LexicalTest(unittest.TestCase):
    def test_identifiers_stay_whole_and_only_matching_cards_rank(self):
        self.assertIn('0x80070057', worker.lexical_tokens('HRESULT 0x80070057 from xperf'))
        self.assertIn('nu1008', worker.lexical_tokens('NuGet NU1008 central package'))
        cards = [{'id': 'a', 'task': 'xperf fails', 'text': 'error 0x80070057 on start', 'files': []},
                 {'id': 'b', 'task': 'unrelated', 'text': 'vue router', 'files': []}]
        self.assertEqual(worker.lexical_ranking('0x80070057', cards), ['a'])


class WorkspaceAliasTest(unittest.TestCase):
    """Names and sub-paths other sources use for one workspace fold into its authoritative root."""

    def setUp(self):
        self.state = tempfile.mkdtemp()

    def write(self, groups):
        with open(os.path.join(self.state, 'workspace-aliases.json'), 'w', encoding='utf-8') as f:
            json.dump({'version': 1, 'groups': groups}, f)

    def test_names_and_paths_resolve_to_the_authoritative_root(self):
        self.write([{'root': 'E:\\DemoWorkspace', 'names': ['DemoWorkspace', '演示工程'],
                     'paths': ['E:\\Tools\\DemoReader', 'E:/DemoWorkspace/Assistant']}])
        groups = worker.load_alias_groups(self.state)
        self.assertEqual(worker.workspace_root('E:\\DemoWorkspace', groups), 'E:\\DemoWorkspace')
        self.assertEqual(worker.workspace_root('e:/demoworkspace/', groups), 'E:\\DemoWorkspace')
        self.assertEqual(worker.workspace_root('DemoWorkspace', groups), 'E:\\DemoWorkspace')
        self.assertEqual(worker.workspace_root('演示工程', groups), 'E:\\DemoWorkspace')
        self.assertEqual(worker.workspace_root('E:\\Tools\\DemoReader', groups), 'E:\\DemoWorkspace')
        # An unrelated workspace keeps its own normalized root.
        self.assertEqual(worker.workspace_root('E:\\OtherWorkspace', groups), 'e:/otherworkspace')
        self.assertEqual(worker.workspace_root('', groups), '')

    def test_without_a_config_every_workspace_keeps_its_own_root(self):
        self.assertEqual(worker.load_alias_groups(self.state), [])
        self.assertEqual(worker.workspace_root('E:\\DemoWorkspace', []), 'e:/demoworkspace')
        # A bare name is not a path, so it stays as written.
        self.assertEqual(worker.workspace_root('DemoWorkspace', []), 'DemoWorkspace')

    def test_cards_carry_their_root_and_the_scope_filters_by_it(self):
        self.write([{'root': 'E:\\DemoWorkspace', 'names': ['DemoWorkspace'], 'paths': ['E:\\Tools\\DemoReader']}])
        cards = [
            {'id': 'a', 'kind': 'experience', 'workspace': 'E:\\DemoWorkspace', 'workspace_name': 'DemoWorkspace',
             'source_workspaces': [{'id': 'antigravity:x', 'name': 'DemoWorkspace', 'primary_root': 'E:\\DemoWorkspace', 'roots': ['E:\\DemoWorkspace']}]},
            {'id': 'b', 'kind': 'experience', 'workspace': 'E:\\Tools\\DemoReader', 'workspace_name': 'DemoReader',
             'source_workspaces': [{'id': 'codex:y', 'name': 'DemoReader',
                                    'primary_root': 'E:\\Tools\\DemoReader', 'roots': ['E:\\Tools\\DemoReader']}]},
            {'id': 'c', 'kind': 'experience', 'workspace': 'E:\\OtherWorkspace', 'workspace_name': 'E:\\OtherWorkspace',
             'source_workspaces': []},
        ]
        groups = worker.load_alias_groups(self.state)
        for card in cards:
            roots = [w['primary_root'] for w in card['source_workspaces'] if w.get('primary_root')]
            card['workspace_root'] = worker.workspace_root(roots[0] if roots else card['workspace'], groups)
        self.assertEqual([c['workspace_root'] for c in cards], ['E:\\DemoWorkspace', 'E:\\DemoWorkspace', 'e:/otherworkspace'])
        keep = worker.scope_filter({'workspace_root': 'E:\\DemoWorkspace'})
        self.assertEqual([c['id'] for c in cards if keep(c)], ['a', 'b'])
        keep = worker.scope_filter({'workspace_root': 'e:/otherworkspace'})
        self.assertEqual([c['id'] for c in cards if keep(c)], ['c'])

    def test_time_sorts_order_by_update_or_conversation_date(self):
        cards = [
            {'id': 'a', 'updated_at': '2026-12-01T00:00:00', 'source_date': '2026-11-20'},
            {'id': 'b', 'updated_at': '2026-12-03T00:00:00', 'source_date': ''},
            {'id': 'c', 'updated_at': '2026-12-02T00:00:00', 'source_date': '2026-12-05'},
        ]
        order = lambda name: [c['id'] for c in worker.sort_cards(cards, name)]
        self.assertEqual(order('updated_desc'), ['b', 'c', 'a'])
        self.assertEqual(order('updated_asc'), ['a', 'c', 'b'])
        # Undated cards sort last when newest-first and first when oldest-first.
        self.assertEqual(order('source_desc'), ['c', 'a', 'b'])
        self.assertEqual(order('source_asc'), ['b', 'a', 'c'])
        self.assertEqual(order('anything-else'), ['b', 'c', 'a'])  # unknown falls back to the default


class RecallStatsTest(unittest.TestCase):
    """Recall telemetry only observes: what was returned, at what rank, for which query, and whether it was
    adopted into a conversation. Nothing here ever demotes, deletes or reorders a card."""

    def setUp(self):
        self.state = tempfile.mkdtemp()

    def test_a_search_records_rank_and_query_per_returned_card(self):
        self.assertEqual(worker.load_recall(self.state), {})
        worker.record_recall(self.state, ['a', 'b'], query='PCG  流水线\n 蓝盾')
        worker.record_recall(self.state, ['a'], query='P4 锁')
        stats = worker.load_recall(self.state)
        self.assertEqual((stats['a']['count'], stats['b']['count']), (2, 1))
        self.assertEqual(stats['a']['best_rank'], 1)  # first result in both searches
        self.assertEqual(stats['b']['best_rank'], 2)
        self.assertEqual(stats['a']['queries'], ['PCG 流水线 蓝盾', 'P4 锁'])  # whitespace normalized
        self.assertTrue(stats['a']['last_at'] >= stats['a']['first_at'])
        # Counting never touches the store itself.
        self.assertEqual(os.listdir(self.state), ['recall-stats.json'])

    def test_a_repeated_query_is_not_stored_twice_and_the_list_is_bounded(self):
        worker.record_recall(self.state, ['a'], query='same')
        worker.record_recall(self.state, ['a'], query='same')
        self.assertEqual(worker.load_recall(self.state)['a']['queries'], ['same'])
        for n in range(worker.RECALL_EVENTS_LIMIT + 10):
            worker.record_recall(self.state, ['a'], query='q%d' % n)
        queries = worker.load_recall(self.state)['a']['queries']
        self.assertEqual(len(queries), worker.RECALL_EVENTS_LIMIT)
        self.assertEqual(queries[-1], 'q%d' % (worker.RECALL_EVENTS_LIMIT + 9))  # newest kept

    def test_panel_browsing_without_a_query_is_not_a_recall(self):
        worker.record_recall(self.state, ['a'], query='', source='list')
        self.assertEqual(worker.load_recall(self.state), {})

    def test_adoption_is_counted_separately_from_recall(self):
        worker.record_recall(self.state, ['a'], query='q')
        worker.record_adoption(self.state, ['a', 'b'])  # b was attached without ever being searched
        stats = worker.load_recall(self.state)
        self.assertEqual((stats['a']['count'], stats['a']['adopted']), (1, 1))
        self.assertEqual((stats['b']['count'], stats['b']['adopted']), (0, 1))
        self.assertTrue(stats['a']['last_adopted_at'])

    def test_counting_nothing_or_an_unwritable_file_never_fails(self):
        worker.record_recall(self.state, [])
        worker.record_adoption(self.state, [])
        self.assertEqual(worker.load_recall(self.state), {})
        os.mkdir(worker.recall_file(self.state))  # a directory where the file should be: the write fails
        worker.record_recall(self.state, ['a'], query='q')  # must not raise
        worker.record_adoption(self.state, ['a'])  # must not raise
        self.assertEqual(worker.load_recall(self.state), {})


if __name__ == '__main__':
    unittest.main()
