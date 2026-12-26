import copy
import base64
import datetime as dt
import importlib.util
import json
import io
from pathlib import Path
import tempfile
import unittest
from unittest import mock

spec = importlib.util.spec_from_file_location('mirror', Path(__file__).with_name('reset-mirror.py'))
mirror = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mirror)
NOW = dt.datetime(2026, 10, 26, 9, 0, tzinfo=dt.timezone.utc)
FIXTURE = {'data': {'latest_reset': {'id': 'historic', 'reset_type': 'regular',
    'announced_at': '2020-01-01T00:00:00Z', 'text': 'Reset',
    'source': {'type': 'x_post', 'author': 'thsottiaux', 'url': 'https://x.com/thsottiaux/status/123'}},
    'scheduled_reset': None, 'active_watch': None,
    'stats': {'total': 1, 'last_reset_at': '2020-01-01T00:00:00Z', 'days_since_last': 100, 'avg_interval_days': 5}},
    'meta': {'api_version': 'v1', 'generated_at': '2026-10-26T09:00:00Z'}}


class MirrorTests(unittest.TestCase):
    def test_fresh_envelope_does_not_age_by_reset_event(self):
        result = json.loads(mirror.produce(lambda: copy.deepcopy(FIXTURE), NOW))
        self.assertEqual(result['upstreamSuccessAtUtc'], '2026-10-26T09:00:00Z')
        self.assertEqual(result['data']['latest_reset']['announced_at'], '2020-01-01T00:00:00Z')
        self.assertEqual(result['mirrorSchemaVersion'], 1)
        self.assertEqual(result['source'], mirror.SOURCE)

    def test_failure_preserves_prior_snapshot_and_timestamp(self):
        for failure in (TimeoutError(), ValueError(), OSError()):
            with tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / 'status.json'
                previous = mirror.write_snapshot(path, lambda: FIXTURE, NOW)
                def fail():
                    raise failure
                with self.assertRaises(type(failure)):
                    mirror.write_snapshot(path, fail, NOW + dt.timedelta(hours=1))
                self.assertEqual(path.read_bytes(), previous)
                self.assertFalse(path.with_suffix('.tmp').exists())

    def test_invalid_success_does_not_write(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'status.json'
            with self.assertRaises(ValueError):
                mirror.write_snapshot(path, lambda: {'data': None, 'meta': {}}, NOW)
            self.assertFalse(path.exists())

    def test_body_bounds_duplicates_and_json(self):
        for body in (b'', b' ' * 65537, b'{"data":{},"data":{},"meta":{}}', b'\xff', b'{"data":NaN}', b'[]'):
            with self.assertRaises((ValueError, UnicodeError)):
                mirror.parse(body)

    def test_schema_bounds(self):
        for mutate in (
            lambda x: x['meta'].update(api_version='v2'),
            lambda x: x['data']['stats'].update(total=True),
            lambda x: x['data']['stats'].update(avg_interval_days=float('inf')),
            lambda x: x['data']['latest_reset'].update(text='a' * 4097),
            lambda x: x['data']['latest_reset'].update(announced_at='2026-10-26T09:00:00'),
            lambda x: x['data']['latest_reset']['source'].update(url='https://evil.example/123'),
            lambda x: x['data'].update(extra='unexpected'),
        ):
            sample = copy.deepcopy(FIXTURE)
            mutate(sample)
            with self.assertRaises(ValueError):
                mirror.validate(sample)

    def test_scheduled_watch_and_null_links(self):
        sample = copy.deepcopy(FIXTURE)
        sample['data']['scheduled_reset'] = dict(sample['data']['latest_reset'], status='scheduled', scheduled_for='2026-10-26T10:00:00Z')
        sample['data']['latest_reset']['source']['url'] = None
        sample['data']['active_watch'] = {'level': 'strong', 'reset_chance_percent': 50,
            'forecast_window': 'today', 'observed_at': '2026-10-26T09:00:00Z',
            'expires_at': '2026-10-26T10:00:00Z', 'text': '', 'source': {'type': 'observed'}}
        mirror.validate(sample)
        sample['data']['active_watch']['reset_chance_percent'] = 101
        with self.assertRaises(ValueError):
            mirror.validate(sample)

    def test_redirects_rejected(self):
        with self.assertRaises(ValueError):
            mirror.NoRedirect().redirect_request(None, None, 302, '', {}, 'https://evil.example')

    def test_throttle_never_publishes_or_creates_timestamp(self):
        with mock.patch.object(mirror, 'publish') as publish:
            def throttled():
                raise mirror.urllib.error.HTTPError(mirror.SOURCE, 429, 'Throttled', {}, None)
            with self.assertRaises(mirror.urllib.error.HTTPError):
                body = mirror.produce(throttled, NOW)
                mirror.publish(body)
            publish.assert_not_called()

    def test_publish_initializes_only_status_on_orphan_branch(self):
        calls = []
        class Opener:
            def open(self, request, timeout):
                calls.append(request)
                if len(calls) == 1:
                    raise mirror.urllib.error.HTTPError(request.full_url, 404, 'Not found', {}, None)
                return io.BytesIO(json.dumps({'sha': 'a' * 40}).encode())
        with mock.patch.dict(mirror.os.environ, {'GH_TOKEN': 'test-token', 'GITHUB_REPOSITORY': mirror.REPOSITORY}), \
             mock.patch.object(mirror.urllib.request, 'build_opener', return_value=Opener()):
            mirror.publish(mirror.produce(lambda: FIXTURE, NOW), NOW)
        tree = json.loads(calls[1].data)
        self.assertEqual([entry['path'] for entry in tree['tree']], ['status.json'])
        self.assertEqual(json.loads(calls[2].data)['parents'], [])
        self.assertEqual(json.loads(calls[3].data)['ref'], 'refs/heads/reset-data')

    def test_publish_existing_branch_is_non_force(self):
        calls = []
        old = mirror.produce(lambda: FIXTURE, NOW)
        time = NOW + dt.timedelta(minutes=10)
        current = copy.deepcopy(FIXTURE)
        current['meta']['generated_at'] = time.isoformat().replace('+00:00', 'Z')
        class Opener:
            def open(self, request, timeout):
                calls.append(request)
                if len(calls) == 1:
                    payload = {'object': {'sha': 'b' * 40}}
                elif len(calls) == 2:
                    payload = {'encoding': 'base64', 'size': len(old), 'content': base64.b64encode(old).decode()}
                else:
                    payload = {'sha': 'a' * 40}
                return io.BytesIO(json.dumps(payload).encode())
        with mock.patch.dict(mirror.os.environ, {'GH_TOKEN': 'test-token', 'GITHUB_REPOSITORY': mirror.REPOSITORY}), \
             mock.patch.object(mirror.urllib.request, 'build_opener', return_value=Opener()):
            self.assertTrue(mirror.publish(mirror.produce(lambda: current, time), time))
        self.assertTrue(calls[1].full_url.endswith('/contents/status.json?ref='+'b'*40))
        self.assertEqual(json.loads(calls[3].data)['parents'], ['b' * 40])
        self.assertEqual(calls[4].method, 'PATCH')
        self.assertFalse(json.loads(calls[4].data)['force'])

    def test_expired_or_future_origin_never_refreshes_timestamp(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'status.json'
            previous = mirror.write_snapshot(path, lambda: FIXTURE, NOW)
            for delta in (dt.timedelta(minutes=-60), dt.timedelta(minutes=6)):
                sample = copy.deepcopy(FIXTURE)
                sample['meta']['generated_at'] = (NOW + delta).isoformat()
                with self.assertRaises(ValueError):
                    mirror.write_snapshot(path, lambda: sample, NOW)
                self.assertEqual(path.read_bytes(), previous)

    def test_newer_origin_protects_against_later_old_heartbeat(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'status.json'
            newer = copy.deepcopy(FIXTURE)
            newer_time = NOW + dt.timedelta(minutes=10)
            newer['meta']['generated_at'] = newer_time.isoformat()
            newer['data']['latest_reset']['id'] = 'newer'
            previous = mirror.write_snapshot(path, lambda: newer, newer_time)
            result = mirror.write_snapshot(path, lambda: FIXTURE, NOW + dt.timedelta(minutes=20))
            self.assertEqual(result, previous)
            self.assertEqual(path.read_bytes(), previous)

    def test_equal_generation_conflicting_data_rejected(self):
        candidate = copy.deepcopy(FIXTURE)
        candidate['data']['latest_reset']['id'] = 'different'
        a = mirror.parse_mirror(mirror.produce(lambda: FIXTURE, NOW))
        b = mirror.parse_mirror(mirror.produce(lambda: candidate, NOW + dt.timedelta(minutes=1)))
        with self.assertRaises(ValueError):
            mirror.is_newer(b, a)

    def test_conflict_reloads_head_and_skips_older_candidate(self):
        older = mirror.produce(lambda: FIXTURE, NOW)
        candidate = copy.deepcopy(FIXTURE)
        candidate['meta']['generated_at'] = (NOW + dt.timedelta(minutes=1)).isoformat()
        candidate['data']['latest_reset']['id'] = 'candidate'
        winner = copy.deepcopy(FIXTURE)
        winner['meta']['generated_at'] = (NOW + dt.timedelta(minutes=2)).isoformat()
        winner['data']['latest_reset']['id'] = 'winner'
        end = NOW + dt.timedelta(minutes=3)
        winner_body = mirror.produce(lambda: winner, end)
        calls = []
        class Opener:
            def open(self, request, timeout):
                calls.append(request)
                step = len(calls)
                if step in (1, 6):
                    result = {'object': {'sha': ('b' if step == 1 else 'c') * 40}}
                elif step in (2, 7):
                    value = older if step == 2 else winner_body
                    result = {'encoding':'base64', 'size':len(value), 'content':base64.b64encode(value).decode()}
                elif step == 5:
                    raise mirror.urllib.error.HTTPError(request.full_url, 422, 'Conflict', {}, None)
                else:
                    result = {'sha': 'a' * 40}
                return io.BytesIO(json.dumps(result).encode())
        with mock.patch.dict(mirror.os.environ, {'GH_TOKEN': 'test-token', 'GITHUB_REPOSITORY': mirror.REPOSITORY}), \
             mock.patch.object(mirror.urllib.request, 'build_opener', return_value=Opener()):
            self.assertFalse(mirror.publish(mirror.produce(lambda: candidate, end), end))
        self.assertEqual(len(calls), 7)
        self.assertTrue(calls[6].full_url.endswith('/contents/status.json?ref='+'c'*40))

    def test_expired_candidate_rejected_before_network(self):
        body = mirror.produce(lambda: FIXTURE, NOW)
        with mock.patch.dict(mirror.os.environ, {'GH_TOKEN': 'test-token', 'GITHUB_REPOSITORY': mirror.REPOSITORY}), \
             mock.patch.object(mirror.urllib.request, 'build_opener') as opener:
            with self.assertRaises(ValueError):
                mirror.publish(body, NOW + dt.timedelta(hours=1))
            opener.assert_not_called()

    def test_success_replaces_once(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'status.json'
            mirror.write_snapshot(path, lambda: FIXTURE, NOW)
            mirror.write_snapshot(path, lambda: FIXTURE, NOW + dt.timedelta(minutes=10))
            self.assertEqual(json.loads(path.read_bytes())['upstreamSuccessAtUtc'], '2026-10-26T09:10:00Z')


if __name__ == '__main__':
    unittest.main()
