# Anchor: Source/SessionArchive/README.md
import json
import runpy
import tempfile
import unittest
from datetime import datetime, timezone, timedelta
from pathlib import Path
from types import SimpleNamespace

worker = runpy.run_path(str(Path(__file__).resolve().parents[1] / 'Source' / 'SessionMemory' / 'worker.py'))


class MafMemoryTest(unittest.TestCase):
    def test_source_baseline_retry_and_receipts(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            archive = root / 'archive'
            key = 'e' * 64
            folder = archive / 'heron-ai' / key
            folder.mkdir(parents=True)
            args = SimpleNamespace(state_dir=directory, work=directory, archive_dir=str(archive), backfill_days=0)
            state = {'schema': worker['STATE_SCHEMA'], 'sessions': {},
                     'archive': {'sessions': {'old': {'turns_done': 1}}}}
            worker['save_state'](str(root / 'state.json'), state)
            messages = []

            def add(text, days, version):
                when = (datetime.now(timezone.utc) + timedelta(days=days)).isoformat()
                for role in ('user', 'assistant'):
                    messages.append(dict(role=role, at=when, text=text, memory_eligible=True))
                session = dict(source='maf', messages=messages, cwd=str(root / 'orchard'))
                (folder / (version + '.json')).write_text(json.dumps({'sessions': [session]}))
                (archive / 'index.json').write_text(json.dumps({'sessions': {
                    key: {'provider': 'heron-ai', 'fingerprint': version}}}))

            def freeze():
                return worker['freeze'](args, str(root / '.ksf'), str(root / 'empty'))['turns']

            add('historical fruit harvest', -2, 'a' * 64)
            self.assertEqual(freeze(), 0)
            add('new pear harvest', 1, 'b' * 64)
            self.assertEqual(freeze(), 1)
            self.assertEqual(worker['commit'](args)['pending'], 1)
            self.assertEqual(freeze(), 1)
            item = json.loads((root / 'manifest.json').read_text())['sessions'][0]
            self.assertEqual(item['turns'][0]['turn'], 2)
            self.assertEqual(worker['card_provenance'](item, item['turns'][0])['evidence'][0]['session_id'], key)
            (root / 'results.json').write_text(json.dumps({'turns': {key + '#2': {'status': 'written'}}}))
            self.assertEqual(worker['commit'](args)['pending'], 0)
            self.assertEqual(freeze(), 0)

    def test_unmarked_or_inherited_messages_are_not_learned(self):
        messages = [{'role': 'user', 'text': 'seed'}, {'role': 'user', 'text': 'fork', 'memory_eligible': False}]
        self.assertIsNone(worker['memory_turns']('heron-ai', {'messages': messages}))
        self.assertEqual(worker['memory_turns']('heron-ai', {'source': 'maf', 'messages': messages}), [])
        messages.extend([{'role': 'user', 'text': 'fresh pear', 'memory_eligible': True},
                         {'role': 'assistant', 'text': 'ok', 'memory_eligible': True}])
        turns = worker['memory_turns']('heron-ai', {'source': 'maf', 'messages': messages})
        self.assertEqual([turn['turn'] for turn in turns], [3])
