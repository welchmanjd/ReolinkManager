# SPDX-License-Identifier: MIT
# Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
"""Local-only regression tests. These never read the user's login file."""
import asyncio
from contextlib import asynccontextmanager, nullcontext
import json
import os
from datetime import date, datetime, timedelta, timezone
from io import BytesIO, StringIO
from ipaddress import IPv4Address, IPv4Network
from pathlib import Path
import re
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

import camera
import extra_settings
from reolink_aio.exceptions import ApiError, ReolinkConnectionError
from reolink_aio.baichuan.util import calc_crc, decrypt_udp_baichuan, encrypt_udp_baichuan
from xml.etree import ElementTree as ET


SPECS = {
    'camera1': camera.CameraSpec('192.0.2.10', 'Camera 1', 'RLC-810WA'),
    'camera2': camera.CameraSpec('192.0.2.11', 'Camera 2', 'RLC-810WA'),
    'camera3': camera.CameraSpec('192.0.2.12', 'Camera 3', 'Argus 3 Ultra', battery=True),
}


CLIP_START = datetime(2026, 12, 24, 9, 32, 5)


class Abroad(datetime):
    """The clock of a PC in a time zone 8 hours behind UTC."""
    @classmethod
    def now(cls, tz=None):
        moment = datetime(2026, 12, 20, 16, 30, 15, 500_000)
        return moment if tz is None else moment.replace(tzinfo=timezone(timedelta(hours=-8))).astimezone(tz)


def recorded(name, second, seconds, clock, stamped=True):
    """A made-up recording as the camera sends it: ten frames and five pieces of sound for each second. The first frame
    is recorded this many seconds after CLIP_START, and clock is the camera's frame clock at CLIP_START."""
    stamp = int((CLIP_START + timedelta(seconds=second)).replace(tzinfo=timezone.utc).timestamp())
    items = []
    for n in range(round(seconds * 10) + 1):
        body = f'{name}-{n}'.encode() * 3
        key = n % 20 == 0
        extra = struct.pack('<I', stamp + n // 10) if stamped else b''
        time_us = (clock + round(second * 1e6) + n * 100_000) & 0xFFFFFFFF
        items.append((b'00dc' if key else b'01dc') + b'H265' + struct.pack('<IIII', len(body), len(extra), time_us, 0)
                     + extra + body + bytes(-len(body) % 8))
        if n % 2:
            items.append(b'05wb' + struct.pack('<HH', len(body), len(body)) + body + bytes(-len(body) % 8))
    return b''.join(items)


def pick(stream, seconds, step=1000):
    file = BytesIO()
    picker = camera.RecordingPicker(CLIP_START, seconds, file)
    for at in range(0, len(stream), step):
        picker.feed(stream[at:at + step])
    begin, end = picker.find()
    return file.getvalue()[begin:end]


HEADER = b'1002' + bytes(28)


def header(second):
    """The camera names the start of the recording that comes first."""
    t = CLIP_START + timedelta(seconds=second)
    return b'1002' + bytes(14) + bytes((t.year - 1900, t.month, t.day, t.hour, t.minute, t.second)) + bytes(8)


class CameraTests(unittest.IsolatedAsyncioTestCase):
    def test_whole_recording_is_taken_out_from_between_its_neighbours(self):
        for clock in (5_000_000, 0xFFFFFFFF - 12_000_000):  # The frame clock also starts again in the middle.
            wanted = recorded('wanted', 0, 37.5, clock)
            before, after = recorded('before', -1, 9, clock), recorded('after', 32, 7, clock)
            soon, later = recorded('soon', 38, 2, clock), recorded('later', 39, 0.5, clock)
            for stream in (wanted, before + wanted + after, wanted + soon, wanted + later):
                for step in (7, 1000, len(stream) + 99):
                    self.assertEqual(pick(HEADER + stream, 36, step), wanted)

    def test_earlier_recording_that_ends_in_the_same_second_is_left_out(self):
        clock = 5_000_000
        wanted, before = recorded('wanted', 0, 55.6, clock), recorded('before', 0, 5.7, clock)
        self.assertEqual(pick(HEADER + before + wanted, 54), wanted)

    def test_recording_that_joins_the_next_one_without_a_border_is_refused(self):
        # The next recording goes on to the end of the request, whether the camera takes that to the start or the end of the second.
        wanted = recorded('wanted', 0, 30.8, 0)
        for until in (34, 34.9):
            with self.assertRaises(camera.ClipUnclear):
                pick(HEADER + wanted + recorded('next', 30.9, until - 30.9, 0), 30)

    def test_recording_that_joins_the_one_before_without_a_border_is_refused(self):
        wanted, before = recorded('wanted', 0.9, 30.5, 0), recorded('before', 0, 0.8, 0)
        alone = recorded('wanted', 0, 30.5, 0)
        self.assertEqual(pick(header(0) + alone, 30), alone)
        with self.assertRaises(camera.ClipUnavailable):
            pick(header(-20) + before + wanted, 30)

    def test_recording_without_time_stamps_is_refused(self):
        with self.assertRaises(camera.ClipUnclear):
            pick(HEADER + recorded('wanted', 0, 30.8, 0, stamped=False), 30)

    def test_recording_with_a_missing_part_is_refused(self):
        wanted, after = recorded('wanted', 0, 30.8, 0), recorded('after', 32, 2, 0)
        hole = wanted[:5000] + wanted[5003:]
        for stream in (wanted[:-5], hole, hole + after, recorded('wanted', 0, 29.3, 0), recorded('wanted', 0, 29.3, 0) + after):
            with self.assertRaises(camera.ClipUnavailable) as caught:
                pick(HEADER + stream, 30)
            self.assertNotIsInstance(caught.exception, camera.ClipUnclear)
        self.assertEqual(pick(HEADER + wanted + after[:-5], 30), wanted)  # Only the next one is cut off.

    def test_recording_that_cannot_be_told_apart_or_is_incomplete_is_refused(self):
        clock = 5_000_000
        wanted = recorded('wanted', 0, 30.5, clock)
        for stream in (wanted + recorded('twin', 0, 30.2, clock),  # two that fit
                       recorded('wanted', 0, 34.9, clock)):  # goes on until the end of the request
            with self.assertRaises(camera.ClipUnclear):
                pick(HEADER + stream, 30)
        for stream in (b'', HEADER, recorded('wanted', 0, 20, clock), recorded('other', 3, 30, clock)):
            with self.assertRaises(camera.ClipUnavailable) as caught:
                pick(stream, 30)
            self.assertNotIsInstance(caught.exception, camera.ClipUnclear)

    async def test_saving_asks_for_a_later_end_and_converts_only_the_wanted_recording(self):
        wanted, after = recorded('wanted', 0, 31, 0), recorded('after', 25, 8, 0)
        written, asked = [], []

        async def download(*args):
            asked.append(args[:4])
            yield HEADER + wanted
            yield after

        async def decode(chunks):
            async for chunk in chunks:
                yield chunk

        @asynccontextmanager
        async def writer(path, seconds=None):
            self.assertIsNone(seconds)
            yield SimpleNamespace(write=written.append, drain=AsyncMock())

        client = SimpleNamespace(baichuan=SimpleNamespace(_download_recording=download))
        end = CLIP_START + timedelta(seconds=30)
        with patch.object(camera, 'mp4_writer', writer), patch('builtins.print'), \
                patch.object(camera, 'MediaStream', lambda: SimpleNamespace(_decode_mpegts=decode)):
            await camera.save_clip(client, CLIP_START, end, self.root / 'clip.mp4')
        self.assertEqual(asked, [(0, CLIP_START, end + timedelta(seconds=4), 'main')])
        self.assertEqual(b''.join(written), wanted)
        self.assertEqual(list(self.root.iterdir()), [])  # The received data is not left behind.

    async def write_mp4(self, program, body=None):
        """Run mp4_writer with this Python program in place of FFmpeg. The last argument is the path of the MP4."""
        start = asyncio.create_subprocess_exec
        python = Path(sys.base_prefix) / 'python.exe'  # The one in .venv only starts this one, and holds the pipe open.

        def stand_in(_, *args, **more):
            return start(python, '-c', 'import sys; data = sys.stdin.buffer; path = sys.argv[-1]\n' + program, *args, **more)

        path = self.root / 'clip.mp4'
        with patch.object(camera, 'video_tool', return_value='ffmpeg'), \
                patch.object(camera.asyncio, 'create_subprocess_exec', stand_in):
            async with camera.mp4_writer(path) as mp4:
                if body:
                    await body(mp4)
                mp4.write(b'video')
        return path.read_bytes()

    async def test_full_drive_is_reported_as_the_reason_when_ffmpeg_stops(self):
        async def write_on(mp4):
            while True:
                mp4.write(bytes(1 << 16))
                await mp4.drain()

        async def camera_fails(mp4):
            raise ReolinkConnectionError('the camera went away')

        write = "open(path, 'wb').write(data.read())"
        self.assertEqual(await self.write_mp4(write), b'video')
        # FFmpeg ends with the number of the error, below zero. No space left is 28. A broken recording gives other numbers.
        for name, program, body, error in (
                ('stops early', 'data.read(100)', write_on, 'connection'),
                ('ends a moment after the pipe broke', 'import os, time; data.read(100); os.close(0); time.sleep(.3)', write_on, 'connection'),
                ('fails at the end', write, None, 'ClipUnavailable')):
            for number, expected in ((-28, 'disk_full'), (-13, error), (1, error)):
                with self.subTest(name, number=number), self.assertRaises(Exception) as failed:
                    await self.write_mp4(f'{program}; sys.exit({number})', body)
                self.assertEqual(camera.error_code(failed.exception), expected)
        with self.assertRaises(camera.ClipUnavailable):
            await self.write_mp4("data.read(); open(path, 'wb')")
        with self.assertRaises(ReolinkConnectionError):  # The camera fails, not FFmpeg.
            await self.write_mp4(write, camera_fails)

    async def test_full_drive_while_receiving_is_reported(self):
        class Full(BytesIO):
            def write(self, _):
                raise OSError(28, 'No space left on device')

        async def download(*_):
            yield HEADER + recorded('wanted', 0, 31, 0)

        client = SimpleNamespace(baichuan=SimpleNamespace(_download_recording=download))
        with patch.object(camera, 'TemporaryFile', lambda dir: Full()), patch('builtins.print'), self.assertRaises(OSError) as failed:
            await camera.save_clip(client, CLIP_START, CLIP_START + timedelta(seconds=30), self.root / 'clip.mp4')
        self.assertEqual(camera.error_code(failed.exception), 'disk_full')

    def test_wifi_scan_filters_exact_ssid_and_keeps_all_matching_candidates(self):
        nets = [('Example Wi-Fi', '-59'), ('Example Wi-Fi', '-68'), ('Example Wi-Fi', '-59'),
                ('Guest Wi-Fi', '-40'), ('Example Wi-Fi', '100'), ('Example Wi-Fi', 'unknown')]
        body = ''.join(f'<udid><name>{name}</name><signal>{signal}</signal></udid>' for name, signal in nets)
        result = camera.wifi_scan_result(f'<body><Wifi><udidList>{body}</udidList></Wifi></body>', 'Example Wi-Fi')
        self.assertEqual((result['count'], result['min_dbm'], result['max_dbm']), (3, -68, -59))

    def test_schedule_zero_is_reported_and_invalid_formats_are_ignored(self):
        body = f'''<body><Record><enable>1</enable><typeScheduleList>
          <item><type>MD</type><valueTable>{'0' * 168}</valueTable></item>
          <item><type>people</type><valueTable>{'1' * 168}</valueTable></item>
          <item><type>vehicle</type><valueTable>2</valueTable></item>
        </typeScheduleList></Record></body>'''
        self.assertEqual(camera.project_schedule(ET.fromstring(body), 'Record', 'recording', 'schedule'),
                         {'recording': True, 'schedule': {'MD': 0, 'people': 168}})
        detailed = camera.project_schedule(ET.fromstring(body), 'Record', 'recording', 'schedule', detail=True)
        self.assertEqual(detailed['schedule_hours'], {'MD': '0' * 168, 'people': '1' * 168})

    def test_notification_configuration_projects_status_without_credentials(self):
        root = ET.fromstring('''<body>
          <Email><smtpServer>smtp.example.test</smtpServer><address1>person@example.test</address1>
            <password>smtp-secret</password><loginUser>login-secret</loginUser></Email>
          <Ftp><server></server><port>21</port><onlyFtps>1</onlyFtps>
            <userName>ftp-user</userName><password>ftp-secret</password></Ftp>
        </body>''')
        self.assertEqual(camera.email_settings(root), {'email_recipient_count': 1, 'email_host': 'smtp.example.test'})
        self.assertEqual(camera.ftp_settings(root), {'ftp_server_configured': False, 'ftp_port': 21, 'ftp_require_tls': True})

    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        # Never depend on the cameras configured on this PC.
        for patcher in (patch.dict(camera.CAMERAS, SPECS, clear=True), patch.object(camera, 'ROOT', self.root),
                        patch.object(camera, 'LOCAL', self.root), patch.object(camera, 'CREDENTIALS', self.root / 'login.txt'),
                        patch('sys.stderr', StringIO())):
            patcher.start()
            self.addCleanup(patcher.stop)

    def test_any_number_and_order_of_cameras(self):
        cameras = camera.configured_cameras({'cameras': {
            'garden': {'ip': '192.0.2.1', 'model': 'Argus 3 Ultra'},
            'a': {'ip': '192.0.2.2', 'name': 'Gate', 'model': 'RLC-810WA'},
            'b': {'ip': '192.0.2.3', 'battery': True},
            'c': {'ip': '192.0.2.4', 'model': 'Other'},
            '../escape': {'ip': '192.0.2.5'}, 'broken': None}})
        self.assertEqual(list(cameras), ['garden', 'a', 'b', 'c'])
        self.assertEqual([spec.battery for spec in cameras.values()], [True, False, True, False])
        self.assertEqual((cameras['garden'].port, cameras['b'].port), (48217, 48218))
        self.assertEqual((cameras['b'].model, cameras['b'].name), ('', ''))
        for config in ({}, {'cameras': []}, {'cameras': None}):
            self.assertEqual(camera.configured_cameras(config), {})

    def test_text_login_format(self):
        path = self.root / 'login.txt'
        path.write_text('カメラのパスワードは「dummy !%&」\nユーザー名は「sample」', encoding="utf-8-sig")
        self.assertEqual(camera.credentials('camera1'), ('sample', 'dummy !%&'))
        path.write_text('パスワードは「dummy」', encoding='utf-8')
        with self.assertRaises(camera.CredentialsFormatError):
            camera.credentials('camera1')

    def test_example_login_file_works_only_after_editing(self):
        path = self.root / 'login.txt'
        example = (Path(__file__).parent / 'credentials.example.txt').read_text(encoding='utf-8')

        def edited(user, password):  # Only the two login lines are edited, as a person would do it.
            return example.replace('"ID"', f'"{user}"').replace('"PASSWORD"', f'"{password}"')

        for text in (example, edited('sample', 'PASSWORD'), edited('ID', 'dummy')):
            path.write_text(text, encoding='utf-8')
            with self.assertRaises(camera.CredentialsUnedited) as caught:
                camera.credentials('camera1')
            self.assertEqual(camera.error_code(caught.exception), 'credentials_unedited')
        for password in ('dummy', 'a"b\\c 」d#1'):
            path.write_text(edited('sample', password), encoding='utf-8-sig')
            self.assertEqual(camera.credentials('camera1'), ('sample', password))
        path.write_text('User name: "sample"\nPassword: "dummy"', encoding='utf-8')
        self.assertEqual(camera.credentials('camera1'), ('sample', 'dummy'))
        # The placeholders can also be a real login: in a file written the older way, and in credentials.json.
        for login in (('ID', 'dummy'), ('sample', 'PASSWORD'), ('ID', 'PASSWORD')):
            path.write_text('ユーザー名は「{}」\nパスワードは「{}」'.format(*login), encoding='utf-8')
            self.assertEqual(camera.credentials('camera1'), login)
        path.write_text(example, encoding='utf-8')
        stored = self.root / 'credentials.json'
        stored.write_text('{"username": "ID", "password": "PASSWORD"}', encoding='utf-8')
        self.assertEqual(camera.credentials('camera1'), ('ID', 'PASSWORD'))
        stored.unlink()
        for broken in ('User name: "sample"\nPassword: dummy', 'User name: "a"\nユーザー名は「b」\nPassword: "dummy"'):
            path.write_text(broken, encoding='utf-8')
            with self.assertRaises(camera.CredentialsFormatError):
                camera.credentials('camera1')

    def test_unreadable_login_names_the_problem_but_no_value(self):
        text, stored = self.root / 'login.txt', self.root / 'credentials.json'
        user, password = 'User name / ユーザー名: "sample"\n', 'Password / パスワード: "dummy"\n'
        viewer = (Path(__file__).parent / 'Viewer' / 'CameraService.cs').read_text(encoding='utf-8')
        for problem in camera.LOGIN_PROBLEMS:
            self.assertIn(f'"{problem}" =>', viewer)
        for argument in (password, 'user_line dummy', None):  # Anything but one of the names stays out of the log.
            with patch('sys.stderr', StringIO()) as reported:
                camera.explain(camera.CredentialsFormatError(argument))
            self.assertEqual(reported.getvalue(), '@failed CredentialsFormatError\n')

        def check(problem, cause=''):
            with self.subTest(problem), patch('sys.stderr', StringIO()) as reported:
                with self.assertRaises(camera.CredentialsFormatError) as caught:
                    camera.credentials('camera1')
                self.assertEqual(camera.explain(caught.exception), 'credentials_file')
                # The whole line, so neither the user name nor the password can be in it.
                self.assertEqual(reported.getvalue(), f'@failed CredentialsFormatError={problem}{cause}\n')

        check('missing', '<FileNotFoundError:2')
        for data, problem in ((user.replace('e"', 'e') + password, 'user_line'), (user.replace('"', '”') + password, 'user_line'),
                              (user.replace('sample', '') + password, 'user_line'), (password, 'user_line'),
                              (user + password.replace(': ', '：'), 'password_line'), (user + password.replace('"', ''), 'password_line'),
                              ('', 'both_lines'), ((user + password).replace('"', ''), 'both_lines'),
                              (user * 2 + password, 'user_twice'), (user + 'ユーザー名は「other」\n' + password, 'user_twice'),
                              (user + password * 2, 'password_twice'), (user * 2, 'password_line')):
            text.write_text(data, encoding='utf-8')
            check(problem)
        for encoding in ('cp932', 'utf-16'):
            text.write_text(user + password, encoding=encoding)
            check('encoding', '<UnicodeDecodeError')
        with patch.object(Path, 'read_text', side_effect=PermissionError(13, 'x')):
            text.touch()
            with self.assertRaises(camera.CredentialsFormatError) as caught:
                camera.credentials('camera1')
            self.assertEqual(caught.exception.args, ('unreadable',))
            self.assertIn('unreadable', camera.LOGIN_PROBLEMS)
        text.write_text(user + password, encoding='utf-8')  # A good text file does not hide a problem in credentials.json.
        for data, cause in (('{', '<JSONDecodeError'), ('[]', ''), ('{"username": "sample"}', ''), ('{"cameras": {"camera1": {"password": "dummy"}}}', '')):
            stored.write_text(data, encoding='utf-8')
            check('json', cause)

    async def test_unedited_login_file_never_connects(self):
        (self.root / 'login.txt').write_bytes((Path(__file__).parent / 'credentials.example.txt').read_bytes())
        with patch.object(camera, 'Host') as host:
            for key in SPECS:
                with self.assertRaises(camera.CredentialsUnedited):
                    async with camera.camera(key):
                        pass
            host.assert_not_called()

    def test_camera_login_takes_precedence_and_never_falls_back_when_incomplete(self):
        (self.root / 'login.txt').write_text('ユーザー名は「text」\nパスワードは「t」', encoding='utf-8')
        stored = self.root / 'credentials.json'
        logins = {'cameras': {'camera2': {'username': 'own', 'password': 'o'}, 'camera3': {'username': 'own'}}}
        stored.write_text(json.dumps(logins), encoding='utf-8')
        self.assertEqual(camera.credentials('camera1'), ('text', 't'))
        self.assertEqual(camera.credentials('camera2'), ('own', 'o'))
        with self.assertRaises(camera.CredentialsFormatError):
            camera.credentials('camera3')
        stored.write_text(json.dumps(logins | {'username': 'shared', 'password': 's'}), encoding='utf-8')
        self.assertEqual(camera.credentials('camera1'), ('shared', 's'))
        self.assertEqual(camera.credentials('camera2'), ('own', 'o'))
        for broken in ('[]', '{"cameras": []}', '{"cameras": {"camera1": "x"}}', '{"username": "only"}', '{'):
            stored.write_text(broken, encoding='utf-8')
            with self.assertRaises(camera.CredentialsFormatError):
                camera.credentials('camera1')

    def test_template_and_invalid_values_are_marked(self):
        raw = {'abilities': {'newIspCfg': '22467', 'aitype': '3703', 'ledCtrl': '4111', 'recordCfg': '309'},
               'image': {'Exposure.gainLevel': '50', 'bdNight.mode': 'auto', 'BLC.mode': 'backLight'},
               'detection': {'smartTrackModeAbility': '0', 'smartTrackPt': '1', 'interval': '5', 'maxAlarmTime': '-16'},
               'light': {'preview_auto': '0'},
               'power': {'batteryMode': '0', 'pirEnable': '65664'}}
        result = camera.assess_settings(raw)
        self.assertEqual(result['template'], ['image/Exposure.gainLevel', 'image_exposure', 'image_tint',
                                              'detection/smartTrackModeAbility', 'detection/smartTrackPt'])
        self.assertEqual(result['invalid'], ['power/batteryMode', 'power/pirEnable', 'detection/maxAlarmTime'])
        self.assertEqual(result['abilities']['aitype'], ['people', 'vehicle', 'dog_cat', 'other', 'sensitivity'])
        self.assertIn('spotlight', result['abilities']['ledCtrl'])
        self.assertEqual(result['abilities']['recordCfg'], ['ai_extend'])

    def test_marks_match_the_pages_of_the_official_app(self):
        def marked(led, push, model, **wifi):
            raw = {'abilities': {'ledCtrl': str(led), 'pushAlarm': str(push)}, 'wifi': wifi,
                   'light': {'preview_auto': '0', 'schedule.startHour / startMin / endHour / endMin': '18 0 6 0'},
                   'detection': {'AiDetectCfg[other].area': '100', 'AiDetectCfg[people].area': '100'}}
            return camera.assess_settings(raw, {'model': model, 'wifi_channel': 1})
        wired, battery = marked(38, 7, 'RLC-810WA', type='2'), marked(4111, 43, 'Argus 3 Ultra', type='1')
        self.assertEqual(wired['template'], ['status_led', 'light/preview_auto', 'push_rich', 'detection/AiDetectCfg[other].area'])
        self.assertEqual(battery['template'], ['light/schedule.startHour / startMin / endHour / endMin', 'push_interval',
                                               'detection/AiDetectCfg[other].area'])
        self.assertEqual((wired['invalid'], battery['invalid']), (['wifi_channel'], []))
        self.assertEqual(marked(38, 7, 'E1 Pro', type='2')['invalid'], [])  # An untested model.

    def test_usable_values_are_not_marked(self):
        raw = {'abilities': {'newIspCfg': str(1 << 2 | 1 << 11 | 1 << 14)}, 'image': {'Exposure.gainLevel': '50'},
               'detection': {'smartTrackModeAbility': '14', 'smartTrack': '1'}, 'light': {'preview_auto': '0'},
               'power': {'batteryMode': '3', 'pirEnable': '1', 'recEnable': '0'}}
        result = camera.assess_settings(raw)
        self.assertEqual((result['template'], result['invalid']), ([], []))
        self.assertEqual(camera.assess_settings({}), {'abilities': {}, 'template': [], 'invalid': []})
        self.assertIn('light/preview_auto', camera.assess_settings(
            {'abilities': {'ledCtrl': '1'}, 'light': {'preview_auto': '0'}})['template'])

    def test_starts_the_way_the_viewer_starts_it(self):
        script = Path(camera.__file__).resolve()
        with TemporaryDirectory() as folder:  # Isolated mode, from another folder.
            result = subprocess.run([sys.executable, '-I', '-B', str(script), '--help'], cwd=folder, capture_output=True)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_extra_reads_are_reads_and_parse_empty_replies(self):
        # Commands that write a setting or start an action, from the public protocol notes.
        actions = {2, 18, 19, 23, 25, 36, 39, 41, 43, 45, 47, 51, 53, 55, 57, 59, 65, 66, 67, 69, 71, 77, 82, 84, 92, 98, 99, 100,
                   103, 105, 107, 141, 191, 194, 209, 211, 213, 216, 218, 225, 229, 231, 263, 265, 287, 288, 290, 295, 297, 300,
                   331, 341, 343, 349, 428, 435, 440, 487, 575, 595, 602, 610, 627, 629, 656, 667, 764, 772, 805, 807}
        commands = [command for _, command, _, _ in extra_settings.EXTRA_READS]
        self.assertFalse(actions & set(commands))
        self.assertEqual(len(commands), len(set(commands)))
        for _, command, channel, parse in extra_settings.EXTRA_READS:
            self.assertIn(channel, (None, 0))
            self.assertEqual(parse(ET.fromstring('<body/>')), {}, command)

    def test_extra_values_keep_the_device_text(self):
        parse = {command: parse for _, command, _, parse in extra_settings.EXTRA_READS}
        self.assertEqual(parse[101](ET.fromstring(
            '<body><AutoReboot><enable>1</enable><weekDay>Sunday</weekDay><hour>2</hour><minute>0</minute></AutoReboot></body>')),
            {'AutoReboot.enable': '1', 'AutoReboot.weekDay / hour / minute': 'Sunday 2 0'})
        self.assertEqual(parse[101](ET.fromstring('<body><AutoReboot><enable>1</enable><hour>2</hour></AutoReboot></body>')),
                         {'AutoReboot.enable': '1'})
        table = ('<encodeTable><type>mainStream</type><resolution><width>{0}</width><height>{1}</height></resolution>'
                 '<videoEncType>{2}</videoEncType><framerateTable>{3}</framerateTable><bitrateTable>1,2</bitrateTable></encodeTable>')
        result = parse[146](ET.fromstring('<body><StreamInfoList><StreamInfo>' + table.format(3840, 2160, 1, '20,10')
                                          + table.format(2560, 1440, 0, '30') + '</StreamInfo></StreamInfoList></body>'))
        self.assertEqual(result, {'encodeTable[mainStream].resolution / videoEncType': '3840 2160 1,2560 1440 0',
                                  'encodeTable[mainStream].bitrateTable': '1,2'})
        users = extra_settings.online_users(ET.fromstring(
            '<body><OnlineUserList><OnlineUser><userName>sample</userName><userLevel>1</userLevel><ipAddress>192.0.2.5</ipAddress>'
            '</OnlineUser><OnlineUser><userName>guest</userName><userLevel>2</userLevel></OnlineUser></OnlineUserList></body>'))
        self.assertEqual(users, {'online_users': 'sample（管理者） 192.0.2.5\nguest（ユーザー）'})
        default = ET.fromstring('<body><VideoInput><bright>128</bright><hue>1</hue></VideoInput></body>')
        current = ET.fromstring('<body><VideoInput><bright>90</bright><hue>1</hue><new>1</new></VideoInput></body>')
        self.assertEqual(extra_settings.image_changes(current, default), {'VideoInput / InputAdvanceCfg': 'bright 128 90'})
        self.assertEqual(extra_settings.image_changes(default, default), {'VideoInput / InputAdvanceCfg': 'none'})

    def test_detection_area_ignores_padding_and_rejects_unexpected_tables(self):
        # 60 of 96 columns and 33 of 64 rows are in use. "/" holds six active cells and "A" holds none.
        self.assertEqual(extra_settings.area_percent(('/' * 10 + 'A' * 6) * 64, 60, 33, 96, 64), 100)
        self.assertEqual(extra_settings.area_percent(('/' * 5 + 'A' * 11) * 64, 60, 33, 96, 64), 50)
        self.assertEqual(extra_settings.area_percent('/' * 1340, 120, 67), 100)
        for table, *size in (('/' * 1336, 120, 67), ('*' * 1340, 120, 67), ('', 120, 67), ('/' * 1340, 0, 0), ('AAAA', 60, 33)):
            self.assertIsNone(extra_settings.area_percent(table, *size))

    def test_the_example_in_each_readme_gives_the_result_it_shows(self):
        folder = Path(__file__).resolve().parent
        for name in ('README.md', 'README.en.md'):
            with self.subTest(name):
                blocks = re.findall(r'```python\n(.*?)```', (folder / name).read_text(encoding='utf-8'), re.DOTALL)
                example, = [block for block in blocks if 'area_percent' in block]
                self.assertTrue(example.endswith('# 50\n'), example)
                done = subprocess.run([sys.executable, '-c', example], cwd=folder, capture_output=True, text=True, timeout=30)
                self.assertEqual((done.returncode, done.stdout.strip(), done.stderr), (0, '50', ''))

    def test_functions_that_the_camera_lacks_are_marked(self):
        raw = {'abilities': {'aitype': str(1 << 1 | 1 << 6), 'ptzType': '0'}, 'ptz': {'PtzGuard.timeout': '60'},
               'detection': {'AiDetectCfg[face].area': '100', 'AiDetectCfg[other].area': '100'},
               'wifi': {'mode': 'station'}, 'remote': {'LinkType.type': 'PPPOE', 'PTOP.enable': '1'}}
        self.assertEqual(camera.assess_settings(raw)['template'],
                         ['ptz/PtzGuard.timeout', 'detection/AiDetectCfg[face].area', 'remote/LinkType.type',
                          'detection/AiDetectCfg[other].area'])
        raw['abilities']['ptzType'] = '2'
        self.assertNotIn('ptz/PtzGuard.timeout', camera.assess_settings(raw)['template'])

    async def test_unknown_key_never_connects(self):
        with patch.object(camera, 'Host') as host, patch.object(camera, 'credentials') as credentials:
            with self.assertRaises(KeyError):
                async with camera.camera('unconfigured'):
                    self.fail()
            host.assert_not_called()
            credentials.assert_not_called()

    def test_values_that_the_viewer_repeats_are_the_same_there(self):
        """The viewer is written in C# and has its own copy of these. Change both together."""
        viewer = (Path(__file__).parent / 'Viewer/CameraService.cs').read_text(encoding='utf-8')
        models = re.search(r'SupportedModels = new\(\) \{(.*?)\};', viewer, re.S)[1]
        self.assertEqual({name: battery == 'true' for name, battery in re.findall(r'\["([^"]+)"\] = (\w+)', models)},
                         camera.SUPPORTED_MODELS)
        self.assertEqual(int(re.search(r'WakeSeconds = (\d+);', viewer)[1]), camera.WAKE_LIMIT)
        self.assertIn(f'"{camera.WAKE_LIMIT}秒待ちましたが、', viewer)
        sound = (Path(__file__).parent / 'Viewer/LiveSound.cs').read_text(encoding='utf-8')
        self.assertEqual(int(re.search(r'int Rate = (\d+);', sound)[1]), camera.SOUND_RATE)

    async def test_model_is_compared_only_when_configured(self):
        untested = camera.CameraSpec('192.0.2.20')
        with patch.object(camera, 'Host') as host, patch.dict(camera.CAMERAS, camera4=untested), \
                patch.object(camera, 'credentials', return_value=('sample', 'dummy')):
            fake = host.return_value
            fake.logout = AsyncMock()
            fake.baichuan = AsyncMock()
            fake.baichuan.get_info.return_value = {'type': 'Another model', 'name': 'Any name'}
            async with camera.camera('camera4') as (_, info):
                self.assertEqual(info['type'], 'Another model')

    async def test_default_skips_battery_camera(self):
        with patch('sys.argv', ['camera.py', 'refresh']), patch('builtins.print'), \
                patch.object(camera, 'inspect_camera', new_callable=AsyncMock) as inspect:
            inspect.return_value = {'errors': {}}
            self.assertEqual(await camera.main(), 0)
            self.assertEqual([c.args[0] for c in inspect.await_args_list], ['camera1', 'camera2'])

    async def test_battery_camera_local_udp(self):
        spec = camera.CameraSpec('192.0.2.17', 'Camera 3', 'Argus 3 Ultra', battery=True, port=48218)
        (self.root / 'camera3.uid').write_text('X'*16)
        with patch.object(camera, 'Host') as host, patch.object(camera, 'UidConnection') as udp, \
                patch.dict(camera.CAMERAS, camera3=spec), \
                patch.object(camera, 'credentials', return_value=('sample', 'dummy')), patch('sys.stderr'):
            fake = host.return_value
            fake.uid = 'X'*16
            fake.logout = AsyncMock()
            fake.baichuan = AsyncMock()
            fake.baichuan.get_info.return_value = {'type': 'Argus 3 Ultra', 'name': 'Camera 3'}
            udp.return_value.connection_open = False
            udp.return_value.address = '192.0.2.99'
            async with camera.camera('camera3') as (client, _):
                self.assertIs(client, fake)
            self.assertEqual(camera.known_address('camera3', spec), '192.0.2.99')
            self.assertEqual(udp.call_args.args[:2], (spec.ip, 48218))
            self.assertEqual(host.call_args.kwargs['uid'], 'X'*16)
            self.assertEqual(host.call_args.kwargs['bc_connection'], camera.ConnectionEnum.udp)
            self.assertTrue(host.call_args.kwargs['bc_only'])
            fake.baichuan.login.assert_awaited_once()
            fake.logout.assert_awaited_once()

    async def test_battery_camera_timeout_does_not_submit_credentials(self):
        with patch.object(camera, 'Host') as host, patch.object(camera, 'UidConnection') as udp, \
                patch.object(camera, 'credentials', return_value=('sample', 'dummy')), \
                patch.object(camera, 'battery_uid', return_value='X'*16):
            fake = host.return_value
            fake.logout = AsyncMock()
            fake.baichuan = AsyncMock()
            fake.baichuan._connect_if_needed.side_effect = TimeoutError()
            udp.return_value.connection_open = True
            udp.return_value.close = AsyncMock()
            with self.assertRaises(camera.BatteryUnavailable), patch.object(camera, 'WAKE_LIMIT', 0), \
                    patch('builtins.print'):
                async with camera.camera('camera3'):
                    self.fail()
            fake.baichuan.login.assert_not_called()
            udp.return_value.close.assert_awaited_once()

    async def test_snapshot_action_updates_only_the_still_picture(self):
        with patch('sys.argv', ['camera.py', 'snapshot', '--camera', 'camera1']), patch('builtins.print') as out, \
                patch.object(camera, 'camera') as connect, patch.object(camera, 'snapshot', new_callable=AsyncMock) as still, \
                patch.object(camera, 'recordings', new_callable=AsyncMock) as clips, \
                patch.object(camera, 'describe', new_callable=AsyncMock) as details:
            connect.return_value.__aenter__ = AsyncMock(return_value=('client', {}))
            connect.return_value.__aexit__ = AsyncMock(return_value=False)
            still.return_value = {'width': 1}
            self.assertEqual(await camera.main(), 0)
            still.assert_awaited_once()
            clips.assert_not_called()
            details.assert_not_called()
            self.assertEqual(json.loads(out.call_args.args[0]), {'camera1': {'errors': {}, 'snapshot': {'width': 1}}})

    async def test_sleeping_battery_camera_is_tried_again_and_reports_each_stage(self):
        clock = [0.0]
        attempts = []

        async def connect():
            attempts.append(clock[0])
            clock[0] += camera.WAKE_ATTEMPT
            if len(attempts) < 4:
                raise camera.ReolinkConnectionError('no answer')

        async def pause(seconds):
            clock[0] += seconds

        bc = SimpleNamespace(_connect_if_needed=connect)
        with patch.object(camera, 'monotonic', lambda: clock[0]), patch.object(camera.asyncio, 'sleep', pause), \
                patch('sys.stderr') as err:
            await camera.wake(bc)
        stages = [c.args[0] for c in err.write.call_args_list if c.args[0].startswith('@')]
        self.assertEqual(stages, ['@connecting', '@waiting', '@waiting', '@waiting', '@connected'])
        self.assertEqual(attempts, [0, 14, 28, 42])

    async def test_battery_camera_is_tried_until_the_wake_limit(self):
        # An attempt ends after 12 s, or after 10 s when reolink_aio gives up first. The last attempt is shorter.
        for library_limit, last_start in ((60, 112), (10, 119)):
            clock = [0.0]
            attempts = []
            limits = []

            def timeout(seconds):
                limits.append(seconds)
                return nullcontext()

            async def connect():
                attempts.append(clock[0])
                clock[0] += min(limits[-1], library_limit)
                raise TimeoutError()

            async def pause(seconds):
                clock[0] += seconds

            with self.subTest(library_limit), patch.object(camera, 'monotonic', lambda: clock[0]), \
                    patch.object(camera.asyncio, 'sleep', pause), patch.object(camera.asyncio, 'timeout', timeout), \
                    patch('sys.stderr'):
                with self.assertRaises(camera.BatteryUnavailable):
                    await camera.wake(SimpleNamespace(_connect_if_needed=connect))
                self.assertEqual(clock[0], camera.WAKE_LIMIT)
                self.assertEqual(attempts[-1], last_start)

    async def test_closing_the_viewer_window_cancels_the_reading_and_leaves_the_camera(self):
        for action, *more in (['settings'], ['wifi-scan'], ['refresh'], ['snapshot'], ['history', '--date', '2026-01-15']):
            for waking in (True, False):
                left = []
                reached = asyncio.Event()

                async def hang(*_, **__):
                    reached.set()
                    await asyncio.Event().wait()

                @asynccontextmanager
                async def connect(_):
                    try:
                        if waking:
                            await hang()
                        yield 'client', {}
                    finally:
                        left.append(True)

                read_end, write_end = os.pipe()
                read = os.read
                with self.subTest(action=action, waking=waking), patch.object(camera, 'camera', connect), \
                        patch.object(camera, 'read_settings', hang), patch.object(camera, 'scan_battery_wifi', hang), \
                        patch.object(camera, 'describe', hang), patch.object(camera, 'snapshot', hang), \
                        patch.object(camera, 'recordings', hang), \
                        patch.object(camera.os, 'read', lambda _, size: read(read_end, size)), \
                        patch('sys.argv', ['camera.py', action, '--camera', 'camera3', '--watch', *more]):
                    task = asyncio.create_task(camera.main())
                    await asyncio.wait_for(reached.wait(), 5)
                    self.assertFalse(task.done())
                    os.close(write_end)
                    self.assertEqual(await asyncio.wait_for(task, 5), 2)
                    self.assertEqual(left, [True])
                os.close(read_end)

    async def test_live_view_logs_out_even_if_no_picture_comes(self):
        """The viewer closes it while the camera sends nothing. Waiting for the next picture could take 6 seconds."""
        for profile in ('main', 'sub'):
            with self.subTest(profile=profile):
                await self.close_live_view_without_a_picture(profile)

    async def close_live_view_without_a_picture(self, profile):
        commands, left = [], []
        requested = asyncio.Event()

        async def send(cmd_id, body, **_):
            commands.append((cmd_id, body))
            requested.set()

        client = SimpleNamespace(baichuan=SimpleNamespace(_payload_queue={}, send=send))

        @asynccontextmanager
        async def connect(key):
            try:
                yield client, {}
            finally:
                left.append(key)

        read_end, write_end = os.pipe()
        read = os.read
        with patch.object(camera, 'camera', connect), \
                patch.object(camera.os, 'read', lambda _, size: read(read_end, size)), \
                patch('sys.argv', ['camera.py', 'view', '--camera', 'camera1', '--profile', profile]):
            task = asyncio.create_task(camera.main())
            await asyncio.wait_for(requested.wait(), 5)
            await asyncio.sleep(0.1)
            self.assertFalse(task.done())
            os.close(write_end)
            done, _ = await asyncio.wait([task], timeout=2)  # wait_for would cancel the task itself, and that looks the same.
            self.assertTrue(done)
            self.assertEqual(await task, 2)
        os.close(read_end)
        # Start and stop of the same stream, and nothing else.
        self.assertEqual([command for command, _ in commands], [3, 4])
        self.assertTrue(all(f'<streamType>{profile}Stream</streamType>' in body for _, body in commands))
        self.assertEqual(left, ['camera1'])
        self.assertEqual(client.baichuan._payload_queue, {})

    async def test_closing_during_the_cleanup_does_not_cut_it_short(self):
        """The camera ended the stream, or the work was done. The viewer closes while the camera is being left."""
        for action, close_during, expected in (
                (['view'], 'stop', ['start', 'stop', 'stopped', 'logout', 'logged out']),
                (['view'], 'logout', ['start', 'stop', 'stopped', 'logout', 'logged out']),
                (['view', '--profile', 'main'], 'stop', ['start', 'stop', 'stopped', 'logout', 'logged out']),
                (['view', '--profile', 'main'], 'logout', ['start', 'stop', 'stopped', 'logout', 'logged out']),
                (['settings', '--watch'], 'logout', ['logout', 'logged out'])):
            events, reached = [], asyncio.Event()

            async def slow(first, last):
                events.append(first)
                if first == close_during:
                    reached.set()
                await asyncio.sleep(0.3)
                events.append(last)

            async def send(cmd_id, **_):
                if cmd_id == 3:
                    events.append('start')
                    next(iter(client.baichuan._payload_queue.values())).put_nowait(b'')  # The camera ends the stream.
                else:
                    await slow('stop', 'stopped')

            client = SimpleNamespace(logout=lambda: slow('logout', 'logged out'),
                                     baichuan=SimpleNamespace(_payload_queue={}, send=send, _connection=None))
            read_end, write_end = os.pipe()
            read = os.read
            with self.subTest(action=action, close_during=close_during), \
                    patch.object(camera, 'credentials', return_value=('user', 'secret')), \
                    patch.object(camera, 'connect_wired', AsyncMock(return_value=(client, {}))), \
                    patch.object(camera, 'read_settings', AsyncMock(return_value={})), \
                    patch.object(camera.os, 'read', lambda _, size: read(read_end, size)), \
                    patch('sys.argv', ['camera.py', *action, '--camera', 'camera1']), patch('sys.stdout'), patch('sys.stderr'):
                task = asyncio.create_task(camera.main())
                await asyncio.wait_for(reached.wait(), 5)
                os.close(write_end)
                self.assertEqual(await asyncio.wait_for(task, 5), 2)
                self.assertEqual(events, expected)
            os.close(read_end)

    async def test_live_view_is_standard_unless_asked_and_high_quality_needs_a_wired_camera(self):
        asked = []

        @asynccontextmanager
        async def connect(key):
            yield key, {}

        async def stream(client, profile, hear):
            self.assertIsNone(hear)
            asked.append((client, profile))
            yield 'H264', b'picture'

        async def decoder(codec, size):
            asked.append(size)
            raise EOFError

        with patch.object(camera, 'camera', connect), patch.object(camera, 'live_video', stream), \
                patch.object(camera, 'start_decoder', decoder), patch.object(camera, 'cancel_when_closed'), \
                patch.object(camera.threading, 'Thread'), patch('sys.stderr'):
            for key, options, expected in (
                    ('camera1', [], [('camera1', 'sub'), '640:360']),
                    ('camera3', [], [('camera3', 'sub'), '896:512']),
                    ('camera1', ['--profile', 'main'], [('camera1', 'main'), '2560:1440'])):
                asked.clear()
                with self.subTest(key=key, options=options), patch('sys.argv', ['camera.py', 'view', '--camera', key, *options]):
                    self.assertEqual(await camera.main(), 1)
                    self.assertEqual(asked, expected)
            asked.clear()
            with patch('sys.argv', ['camera.py', 'view', '--camera', 'camera3', '--profile', 'main']), \
                    self.assertRaises(SystemExit):
                await camera.main()
            for name in ('', 'C:\\file', '..\\ReolinkManager-' + 'a' * 32, 'ReolinkManager-' + 'A' * 32):
                with self.subTest(sound=name), patch('sys.argv', ['camera.py', 'view', '--camera', 'camera1', '--sound', name]), \
                        self.assertRaises(SystemExit):
                    await camera.main()
            self.assertEqual(asked, [])

    def test_error_kinds_are_reported_without_their_texts(self):
        secret = 'Baichuan host 192.0.2.10: secret'
        try:
            try:
                raise ConnectionResetError(10054, secret)
            except OSError as e:
                raise ReolinkConnectionError(secret) from e
        except ReolinkConnectionError as e:
            chained = e
        for error, expected, code in (
                (chained, 'failed ReolinkConnectionError<ConnectionResetError:10054', 'connection'),
                (ApiError(secret, rspCode=400), 'failed ApiError:400', 'ApiError'),
                (camera.WrongDevice(), 'failed WrongDevice', 'wrong_device'),
                (OSError(secret), 'failed OSError', 'OSError')):
            with self.subTest(expected), patch.object(camera, 'report') as report:
                self.assertEqual(camera.explain(error), code)
                report.assert_called_once_with(expected)

    async def test_wired_camera_reports_whether_the_connection_or_the_login_failed(self):
        spec = SPECS['camera1']
        for opened, uid, expected in ((None, None, ['connecting']), (object(), None, ['connecting', 'connected']),
                                      (None, 'A1B2C3D4E5F6G7H8', ['connecting', 'searching'])):
            bc = SimpleNamespace(login=AsyncMock(side_effect=TimeoutError), _connection=SimpleNamespace(_transport=opened, connection_open=False))
            client = SimpleNamespace(baichuan=bc, logout=AsyncMock())
            with self.subTest(expected), patch.object(camera, 'Host', return_value=client), patch.object(camera, 'report') as report, \
                    patch.object(camera, 'stored_uid', return_value=uid), patch.object(camera, 'find_by_uid', AsyncMock(return_value=None)), \
                    self.assertRaises(TimeoutError):
                await camera.connect_wired('camera1', spec, ('user', 'secret'))
            self.assertEqual([call.args[0] for call in report.call_args_list], expected)

    async def test_battery_login_does_not_report_the_connection_again(self):
        bc = SimpleNamespace(login=AsyncMock(side_effect=TimeoutError), _connection=SimpleNamespace(_transport=object()))
        with patch.object(camera, 'report') as report, self.assertRaises(TimeoutError):
            await camera.log_in(SimpleNamespace(baichuan=bc), SPECS['camera3'])
        report.assert_not_called()  # Waking the camera has reported it.

    async def test_ready_is_reported_after_the_camera_is_known(self):
        with patch.object(camera, 'credentials', return_value=('user', 'secret')), patch.object(camera, 'leave', AsyncMock()) as leave, \
                patch.object(camera, 'connect_wired', AsyncMock(return_value=('client', {}))), \
                patch.object(camera, 'report', side_effect=OSError) as report, self.assertRaises(OSError):
            async with camera.camera('camera1'):
                self.fail('must not go on')
        report.assert_called_once_with('ready')
        leave.assert_awaited_once()  # Even if the viewer is gone and the report fails, log out.

    async def test_port_in_use_is_not_retried(self):
        error = camera.ReolinkConnectionError('busy')
        error.__cause__ = OSError(10048, 'in use')
        error.__cause__.winerror = 10048

        async def connect():
            raise error

        with patch('sys.stderr'), self.assertRaises(OSError):
            await camera.wake(SimpleNamespace(_connect_if_needed=connect))

    @asynccontextmanager
    async def wired(self, places, spec=SPECS['camera1']):
        """Stand-ins for the cameras at each address: (name, UID) or an exception for the login."""
        logins = []

        def host(address, *_, **__):
            place = places.get(address, camera.ReolinkConnectionError('nothing there'))
            client = SimpleNamespace(uid='unknown', logout=AsyncMock(), baichuan=AsyncMock())

            async def login():
                logins.append(address)
                if isinstance(place, Exception):
                    raise place

            async def get_uid():
                client.uid = place[1]

            client.baichuan.login = login
            client.baichuan.get_uid = get_uid
            if not isinstance(place, Exception):
                client.baichuan.get_info.return_value = {'type': 'RLC-810WA', 'name': place[0]}
            return client

        with patch.object(camera, 'Host', host), patch.object(camera, 'credentials', return_value=('sample', 'dummy')), \
                patch.object(camera, 'find_by_uid', new_callable=AsyncMock) as find, \
                patch.dict(camera.CAMERAS, camera1=spec):
            find.return_value = None
            yield logins, find

    async def test_wired_camera_saves_its_uid_and_is_found_after_its_address_changed(self):
        uid = 'A' * 16
        async with self.wired({'192.0.2.10': ('Camera 1', uid)}) as (logins, find):
            async with camera.camera('camera1'):
                pass
            find.assert_not_called()
            self.assertEqual((self.root / 'camera1.uid').read_text(), uid)
            self.assertFalse((self.root / 'camera1.address').exists())
        async with self.wired({'192.0.2.99': ('Camera 1', uid)}) as (logins, find):
            find.return_value = '192.0.2.99'
            for _ in range(2):  # The second connection goes straight to the new address.
                async with camera.camera('camera1'):
                    pass
            find.assert_awaited_once_with(uid, '192.0.2.10')
            self.assertEqual(logins, ['192.0.2.10', '192.0.2.99', '192.0.2.99'])
        corrected = camera.CameraSpec('192.0.2.50', 'Camera 1', 'RLC-810WA')
        async with self.wired({'192.0.2.50': ('Camera 1', uid)}, corrected) as (logins, find):
            async with camera.camera('camera1'):  # A corrected cameras.json takes precedence.
                pass
            self.assertEqual(logins, ['192.0.2.50'])

    async def test_cameras_of_the_same_model_that_swapped_addresses_are_told_apart(self):
        (self.root / 'camera1.uid').write_text('A' * 16)
        unnamed = camera.CameraSpec('192.0.2.10', model='RLC-810WA')
        places = {'192.0.2.10': ('Camera 2', 'B' * 16), '192.0.2.11': ('Camera 1', 'A' * 16)}
        async with self.wired(places, unnamed) as (logins, find):
            find.return_value = '192.0.2.11'
            async with camera.camera('camera1') as (client, _):
                self.assertEqual(client.uid, 'A' * 16)
            find.return_value = None
            (self.root / 'camera1.address').unlink()
            with self.assertRaises(camera.WrongDevice):
                async with camera.camera('camera1'):
                    self.fail()

    async def test_search_result_needs_the_uid_and_a_failure_at_the_same_address_is_not_repeated(self):
        (self.root / 'camera1.uid').write_text('A' * 16)
        async with self.wired({'192.0.2.99': ('Camera 1', 'unknown')}) as (logins, find):
            find.return_value = '192.0.2.99'
            with self.assertRaises(camera.UidUnconfirmed):
                async with camera.camera('camera1'):
                    self.fail()
            self.assertFalse((self.root / 'camera1.address').exists())
        async with self.wired({'192.0.2.10': camera.CredentialsInvalidError('refused')}) as (logins, find):
            find.return_value = '192.0.2.10'
            with self.assertRaises(camera.CredentialsInvalidError):
                async with camera.camera('camera1'):
                    self.fail()
            self.assertEqual(logins, ['192.0.2.10'])  # The password is not sent a second time.

    async def test_camera_that_does_not_tell_its_uid_still_connects(self):
        async with self.wired({'192.0.2.10': ('Camera 1', 'unknown')}) as (logins, find):
            async with camera.camera('camera1'):
                pass
            self.assertFalse((self.root / 'camera1.uid').exists())

    async def test_camera_that_no_longer_tells_its_uid_needs_the_search_to_confirm_it(self):
        (self.root / 'camera1.uid').write_text('A' * 16)
        unnamed = camera.CameraSpec('192.0.2.10', model='RLC-810WA')
        async with self.wired({'192.0.2.10': ('Camera 2', 'unknown')}, unnamed) as (logins, find):
            with self.assertRaises(camera.UidUnconfirmed) as caught:
                async with camera.camera('camera1'):
                    self.fail()
            self.assertEqual(camera.error_code(caught.exception), 'timeout')
            self.assertEqual(logins, ['192.0.2.10'])
            find.return_value = '192.0.2.10'
            async with camera.camera('camera1'):
                pass
            find.assert_awaited_with('A' * 16, '192.0.2.10')

    async def test_an_error_while_reading_does_not_start_a_search(self):
        (self.root / 'camera1.uid').write_text('A' * 16)
        async with self.wired({'192.0.2.10': ('Camera 1', 'A' * 16)}) as (logins, find):
            with self.assertRaises(TimeoutError):
                async with camera.camera('camera1'):
                    raise TimeoutError
            find.assert_not_called()

    def test_damaged_address_file_is_ignored(self):
        spec = SPECS['camera1']
        for text in ('', '[]', '{}', '{"configured": "192.0.2.10", "found": "elsewhere"}', '{"configured": "192.0.2.10"}'):
            (self.root / 'camera1.address').write_text(text)
            self.assertEqual(camera.known_address('camera1', spec), spec.ip)

    async def test_greeting_reaches_every_address_and_continues_with_the_one_that_answers(self):
        """A stand-in camera on this PC. It answers from another port, as the real ones do."""
        uid = 'A' * 16
        greetings = []

        class Camera(asyncio.DatagramProtocol):
            def datagram_received(self, data, sender):
                number = int.from_bytes(data[12:16], 'little')
                greeting = ET.fromstring(decrypt_udp_baichuan(data[20:], number))
                greetings.append(greeting[0].tag)
                if greeting.findtext('C2D_C/uid') != uid:
                    return
                body = f"<P2P><D2C_C_R><rsp>0</rsp><cid>{greeting.findtext('C2D_C/cid')}</cid><did>7</did></D2C_C_R></P2P>"
                payload = encrypt_udp_baichuan(body, number)
                answering.sendto(data[:4] + len(payload).to_bytes(4, 'little') + data[8:16] + calc_crc(payload) + payload, sender)

        loop = asyncio.get_running_loop()
        listening, _ = await loop.create_datagram_endpoint(Camera, local_addr=('127.0.0.1', 0))
        answering, _ = await loop.create_datagram_endpoint(Camera, local_addr=('127.0.0.1', 0))
        try:
            with patch.object(camera, 'EVERYONE', '127.0.0.1'), \
                    patch.object(camera.udp, 'UDP_CONNECT_PORT', listening.get_extra_info('sockname')[1]):
                self.assertEqual(await camera.find_by_uid(uid, '127.0.0.2'), '127.0.0.1')
                with patch.object(camera, 'SEARCH_LIMIT', 0.7):
                    self.assertIsNone(await camera.find_by_uid('B' * 16, '127.0.0.2'))
        finally:
            listening.close()
            answering.close()
        self.assertGreaterEqual(greetings.count('C2D_C'), 3)  # The greeting is repeated until something answers.
        self.assertEqual(greetings.count('C2D_DISC'), 1)

    async def test_battery_camera_that_misses_the_broadcast_is_greeted_at_every_address(self):
        for sweep in (False, True):
            connection = camera.UidConnection('192.0.2.17', uid='A' * 16)
            connection.sweep = sweep
            sent = set()
            connection._transport = SimpleNamespace(sendto=lambda data, target: sent.add(target))
            with patch.object(camera, 'SWEEP_FIRST', 0), patch.object(camera.udp, 'UDP_CON_RESEND_INTERVAL', 0.01), \
                    patch.object(camera, 'pc_networks', return_value={IPv4Network('192.0.2.0/24')}), \
                    self.assertRaises(TimeoutError):
                async with asyncio.timeout(0.1):
                    await connection._resend_udp_con(b'greeting', 1)
            self.assertIn(('192.0.2.17', 2015), sent)
            self.assertIn(('192.0.2.255', 2015), sent)
            self.assertEqual(('192.0.2.99', 2015) in sent, sweep)

    async def test_search_covers_the_network_that_windows_reports(self):
        home, moved, vpn = map(IPv4Network, ('192.0.2.0/24', '198.51.100.0/24', '10.8.0.0/16'))
        cases = [  # networks of the PC, last known address, number of other addresses greeted, broadcast address
            ({home}, '192.0.2.17', 253, '192.0.2.255'),
            ({moved}, '192.0.2.17', 254, '198.51.100.255'),  # The router was replaced: the first part changed too.
            ({IPv4Network('192.168.10.0/23')}, '192.168.11.17', 509, '192.168.11.255'),
            ({IPv4Network('192.0.2.128/25')}, '192.0.2.142', 125, '192.0.2.255'),
            ({home, vpn}, '192.0.2.17', 253, '192.0.2.255'),
            ({moved, vpn}, '192.0.2.17', 0, None),  # Not clear which one is the home network.
            ({vpn}, '10.8.0.17', 0, '10.8.255.255'),  # Too large.
            (set(), '192.0.2.17', 0, None)]
        for networks, address, count, broadcast in cases:
            connection = camera.UidConnection(address, uid='A' * 16)
            connection.sweep = True
            sent = set()
            connection._transport = SimpleNamespace(sendto=lambda data, target: sent.add(target[0]))
            with self.subTest(networks=networks), patch.object(camera, 'pc_networks', return_value=set(networks)), \
                    patch.object(camera, 'SWEEP_FIRST', 0), patch.object(camera.udp, 'UDP_CON_RESEND_INTERVAL', 0.01), \
                    self.assertRaises(TimeoutError):
                async with asyncio.timeout(0.1):
                    await connection._resend_udp_con(b'greeting', 1)
            others = sent - {'255.255.255.255', address, broadcast}
            self.assertEqual(len(others), count)
            self.assertLessEqual({'255.255.255.255', address, broadcast} - {None}, sent)
            self.assertTrue(all(any(IPv4Address(o) in n and IPv4Address(broadcast) in n for n in networks) for o in others))

    def test_networks_of_this_pc_are_readable(self):
        for network in camera.pc_networks():
            self.assertLessEqual(network.prefixlen, 30)
            self.assertFalse(network.is_loopback)

    async def test_search_survives_a_refusal_from_the_old_address_and_closes_at_once(self):
        """Another device can have the old address by now, and refuse the greeting."""
        with patch.object(camera, 'EVERYONE', '127.0.0.1'), patch.object(camera.udp, 'UDP_CONNECT_PORT', 9):
            connection = camera.UidConnection('127.0.0.2', uid='A' * 16)
            with self.assertRaises(TimeoutError):
                async with asyncio.timeout(0.7):
                    await connection.connect()
            transport = connection._transport
            self.assertIsNotNone(transport._read_fut)  # Still receiving.
            async with asyncio.timeout(1):
                await connection.close()
            await asyncio.sleep(0)
            self.assertEqual(transport._sock, None)

    async def test_wrong_device_logs_out(self):
        with patch.object(camera, 'Host') as host, \
                patch.object(camera, 'credentials', return_value=('sample', 'dummy')):
            fake = host.return_value
            fake.logout = AsyncMock()
            fake.baichuan = AsyncMock()
            fake.baichuan.get_info.return_value = {'type': 'other'}
            with self.assertRaises(camera.WrongDevice):
                async with camera.camera('camera1'):
                    self.fail()
            fake.logout.assert_awaited_once()
            fake.baichuan.snapshot.assert_not_called()

    async def test_bad_image_keeps_previous(self):
        path = self.root / 'snapshot.jpg'
        path.write_bytes(b"previous")
        fake = AsyncMock()
        fake.baichuan.snapshot.return_value = b"corrupt"
        with self.assertRaises(ValueError):
            await camera.snapshot(fake, self.root)
        self.assertEqual(path.read_bytes(), b"previous")

    async def test_recordings_newest_first_and_empty(self):
        now = datetime.now()
        fake = AsyncMock()
        fake.baichuan.search_vod_files.return_value = [
            SimpleNamespace(start_time=now - timedelta(minutes=m), end_time=now,
                            duration=timedelta(minutes=m), size=100, file_name=str(m))
            for m in (20, 10)]
        result = await camera.recordings(fake, self.root)
        self.assertEqual(result['count'], 2)
        path = self.root / 'recordings.json'
        self.assertEqual([row['file'] for row in json.loads(path.read_text())['clips']], ['10', '20'])
        fake.baichuan.search_vod_files.return_value = []
        await camera.recordings(fake, self.root)
        self.assertEqual(json.loads(path.read_text())['clips'], [])

    def test_playback_limited_to_exact_listed_clip(self):
        folder = self.root / 'output' / 'camera2'
        folder.mkdir(parents=True)
        start = datetime(2026, 12, 15, 23, 59, 58)
        end = start + timedelta(seconds=20)
        row = {'start': start.isoformat(), 'end': end.isoformat(), 'file': '../ignored'}
        (folder / 'recordings.json').write_text(json.dumps({'clips': [row]}))
        self.assertEqual(camera.recording_range('camera2', start, end), (start, end))
        for args in [('camera2', start, end + timedelta(seconds=10)), ('camera2', end, start), ('camera2', None, None), ('unconfigured', start, end)]:
            with self.assertRaises(camera.ClipUnavailable):
                camera.recording_range(*args)

    def test_recording_being_saved_stays_available_after_the_list_is_updated(self):
        folder = self.root / 'output' / 'camera2'
        folder.mkdir(parents=True)
        end = CLIP_START + timedelta(seconds=20)
        row = {'start': '2026-12-24T09:32:05', 'end': '2026-12-24T09:32:25'}
        (folder / 'recordings-saving.json').write_text(json.dumps({'clips': [row]}))
        (folder / 'recordings.json').write_text('{"clips": []}')
        self.assertEqual(camera.recording_range('camera2', CLIP_START, end, saving=True), (CLIP_START, end))
        with self.assertRaises(camera.ClipNotIndexed):
            camera.recording_range('camera2', CLIP_START, end)
        # Earlier versions wrote the time zone too.
        row = {'start': '2026-12-24T09:32:05+09:00', 'end': '2026-12-24T09:32:25+09:00'}
        (folder / 'recordings.json').write_text(json.dumps({'clips': [row]}))
        self.assertEqual(camera.recording_range('camera2', CLIP_START, end), (CLIP_START, end))

    async def test_history_keeps_recent_index_and_uses_selected_day(self):
        folder = self.root / 'output' / 'camera3'
        folder.mkdir(parents=True)
        recent = folder / 'recordings.json'
        recent.write_text('{"clips": []}')
        start = datetime(2026, 12, 16)
        end = start + timedelta(seconds=20)
        fake = AsyncMock()
        fake.baichuan.search_vod_files.return_value = [
            SimpleNamespace(start_time=moment, end_time=moment + timedelta(seconds=20),
                            duration=timedelta(seconds=20), size=100, file_name='clip.mp4')
            for moment in (start - timedelta(seconds=1), start, start + timedelta(days=1))]
        result = await camera.recordings(fake, folder, day=start.date())
        self.assertEqual(result['count'], 1)
        fake.baichuan.search_vod_files.assert_awaited_once_with(0, start, start + timedelta(days=1, seconds=-1), 'main')
        self.assertEqual(recent.read_text(), '{"clips": []}')
        self.assertEqual(camera.recording_range('camera3', start, end, start.date()), (start, end))
        with self.assertRaises(camera.ClipUnavailable):
            camera.recording_range('camera3', start, end)

    async def test_recordings_keep_the_time_of_the_cameras_own_clock(self):
        # Wherever the camera is, and whether or not the library knows its time zone. The camera is asked for the same time.
        folder = self.root / 'output' / 'camera1'
        day = date(2026, 12, 19)
        for hours in (None, 9, 1, -8, 5.5):
            zone = None if hours is None else timezone(timedelta(hours=hours))
            starts = [datetime(2026, 12, 18, 23, tzinfo=zone) + timedelta(hours=n) for n in range(26)]
            search = AsyncMock(return_value=[SimpleNamespace(start_time=start, end_time=start + timedelta(seconds=20), duration=timedelta(seconds=20),
                                                             size=100, file_name=str(n)) for n, start in enumerate(starts)])
            with self.subTest(hours):
                result = await camera.recordings(SimpleNamespace(baichuan=SimpleNamespace(search_vod_files=search)), folder, day=day)
                self.assertEqual(result, {'start': '2026-12-19T00:00:00', 'end': '2026-12-19T23:59:59', 'count': 24})
                search.assert_awaited_once_with(0, datetime(2026, 12, 19), datetime(2026, 12, 19, 23, 59, 59), 'main')
                rows = json.loads((folder / 'recordings-2026-12-19.json').read_text())['clips']
                self.assertEqual([row['start'] for row in rows], [f'2026-12-19T{hour:02}:00:00' for hour in range(23, -1, -1)])
                wanted = datetime(2026, 12, 19, 17), datetime(2026, 12, 19, 17, 0, 20)
                self.assertEqual(camera.recording_range('camera1', *wanted, day), wanted)

    async def test_today_is_the_day_on_the_pc_in_any_time_zone(self):
        now = Abroad.now()
        folder = self.root / 'output' / 'camera1'
        bc = SimpleNamespace(search_vod_files=AsyncMock(return_value=[]), search_vod_days=AsyncMock(return_value=[[now.date()]]))
        client = SimpleNamespace(baichuan=bc)
        with patch.object(camera, 'datetime', Abroad):
            await camera.recordings(client, folder, day=now.date())
            await camera.recordings(client, folder)
            result = await camera.recording_calendar(client, folder, date(2026, 12, 1), 1)
            self.assertEqual([call.args[1:3] for call in bc.search_vod_files.await_args_list],
                             [(datetime(2026, 12, 20), now.replace(microsecond=0)), (now.replace(microsecond=0) - timedelta(days=1), now.replace(microsecond=0))])
            self.assertEqual(result['checked'], {'2026-12': '2026-12-20'})
            self.assertEqual(bc.search_vod_days.await_args.args[2], now)
            for action, day, allowed in (('history', '2026-12-20', True), ('history', '2026-12-21', False),
                                         ('calendar', '2026-12-01', True), ('calendar', '2027-01-01', False)):
                with self.subTest((action, day)), patch.object(sys, 'argv', ['camera.py', action, '--camera', 'camera1', '--date', day]), \
                        patch.object(camera, 'camera', side_effect=TimeoutError), patch.object(sys, 'stderr', StringIO()):
                    if allowed:
                        self.assertEqual(await camera.main(), 1)  # Accepted, and then the camera did not answer.
                    else:
                        with self.assertRaises(SystemExit):
                            await camera.main()

    async def test_clock_of_the_camera_is_compared_the_right_way_round(self):
        ok = AsyncMock()
        for seconds, shown in ((300, 300), (-300, -300), (5, 0), (-5, 0)):
            now = datetime.now()
            at = now + timedelta(seconds=seconds)
            # The library has the clock as the camera told it. Its own time() has the difference reversed.
            settings = {'Time': {'year': at.year, 'mon': at.month, 'day': at.day, 'hour': at.hour, 'min': at.minute, 'sec': at.second, 'timeZone': 28800}}
            client, _ = self.reading({}, GetTime=ok, _time_settings=settings, time=lambda: (now - (at - now)).replace(tzinfo=timezone(timedelta(hours=-8))))
            result = await camera.describe(client, {}, SPECS['camera1'])
            with self.subTest(seconds):
                self.assertEqual(result['clock'], at.isoformat(timespec='seconds'))
                self.assertAlmostEqual(result['clock_offset_seconds'], shown, delta=2 if shown else 0)

    async def test_recording_calendar_keeps_other_months_and_reports_failed_month(self):
        folder = self.root / 'output' / 'camera3'
        folder.mkdir(parents=True)
        path = folder / 'recording-days.json'
        path.write_text(json.dumps({'months': {'2026-10': ['2026-10-15']}, 'checked': {'2026-10': '2026-11-01'}}))
        first, hit = date(2026, 8, 1), date(2026, 9, 8)
        fake = AsyncMock()
        fake.baichuan.search_vod_days.side_effect = [[[hit]], TimeoutError('192.0.2.10')]
        with patch.object(camera, 'report') as report:
            result = await camera.recording_calendar(fake, folder, first, 2)
        self.assertEqual(result['unavailable'], ['2026-08'])
        report.assert_called_once_with('failed TimeoutError')  # For the viewer's log, which gets no other sign of it.
        self.assertEqual(result['checked']['2026-10'], '2026-11-01')
        self.assertEqual(result['months'], {'2026-10': ['2026-10-15'], '2026-09': ['2026-09-08']})
        self.assertEqual(json.loads(path.read_text())['months'], result['months'])
        self.assertEqual([call.args[1].month for call in fake.baichuan.search_vod_days.await_args_list], [9, 8])

    async def test_month_is_always_asked_for_again(self):
        # Also one that has ended: a full SD card loses its oldest recordings.
        folder = self.root / 'output' / 'camera1'
        path = folder / 'recording-days.json'
        folder.mkdir(parents=True)
        month, today = date(2026, 9, 1), date.today().isoformat()
        days = {'2026-09': ['2026-09-10']}
        for checked in ({'2026-09': '2026-09-30'}, {'2026-09': '2026-10-01'}, None):
            path.write_text(json.dumps({'months': days} | ({} if checked is None else {'checked': checked})))
            client = SimpleNamespace(baichuan=SimpleNamespace(search_vod_days=AsyncMock(return_value=[[date(2026, 9, 20), date(2026, 9, 30)]])))
            with self.subTest(checked):
                result = await camera.recording_calendar(client, folder, month, 1)
                self.assertEqual(result, {'months': {'2026-09': ['2026-09-20', '2026-09-30']}, 'checked': {'2026-09': today}, 'unavailable': []})
                self.assertEqual(json.loads(path.read_text()), {key: result[key] for key in ('months', 'checked')})
        path.write_text(json.dumps({'months': days}))
        client.baichuan.search_vod_days = AsyncMock(side_effect=TimeoutError)
        result = await camera.recording_calendar(client, folder, month, 1)
        self.assertEqual(result, {'months': days, 'checked': {}, 'unavailable': ['2026-09']})  # What was known stays, but is not checked.

    def small_video(self, encoder, fmt, *more):
        """A real video of 2 seconds from FFmpeg, or skip the test where FFmpeg or this encoder is not installed."""
        installed = patch.object(camera, 'ROOT', Path(camera.__file__).resolve().parent)
        installed.start()
        self.addCleanup(installed.stop)
        try:
            made = subprocess.run([camera.video_tool('ffmpeg'), '-v', 'error', '-f', 'lavfi', '-i', 'testsrc=size=320x240:rate=10:duration=2',
                                   '-pix_fmt', 'yuv420p', '-c:v', encoder, *more, '-f', fmt, 'pipe:1'], capture_output=True, timeout=30)
        except FileNotFoundError:
            self.skipTest('FFmpeg is not installed')
        if made.returncode:
            self.skipTest(f'this FFmpeg has no {encoder}')
        return made.stdout

    def reading(self, replies, **parts):
        """A made-up camera that answers these commands, and refuses all others."""
        sent = []

        async def send(cmd_id, channel=None, body='', extension='', retry=3):
            sent.append((cmd_id, channel, retry))
            reply = replies.get(cmd_id)
            if reply is None:
                raise ApiError('refused', rspCode=405)
            return f'<body>{reply(body) if callable(reply) else reply}</body>'

        refuse = AsyncMock(side_effect=ApiError('refused', rspCode=405))
        bc = SimpleNamespace(**dict.fromkeys(('GetHddInfo', 'get_wifi_signal', 'GetTime', 'GetEnc', 'get_ports', 'get_battery_info', 'GetPirInfo',
                                              'GetMdAlarm', 'get_floodlight', 'GetAudioCfg', 'get_status_led'), refuse),
                             send=send, _connection=SimpleNamespace(_host='192.0.2.77'), _username='user', _ports={})
        client = SimpleNamespace(baichuan=bc, hdd_info=[], _enc_settings={}, _battery={}, _audio_settings={}, _status_led_settings={}, _ir_settings={},
                                 whiteled_settings=lambda _: None, whiteled_mode=lambda _: None, wifi_signal=lambda _: None, _time_settings=None,
                                 battery_temperature=lambda _: None, battery_percentage=lambda _: None, pir_enabled=lambda _: None)
        for name, value in parts.items():
            setattr(bc if hasattr(bc, name) else client, name, value)
        return client, sent

    async def test_overview_projects_each_answer_and_names_what_failed(self):
        ok = AsyncMock()
        at = (datetime.now() + timedelta(seconds=90)).replace(microsecond=0)
        clock = {'year': at.year, 'mon': at.month, 'day': at.day, 'hour': at.hour, 'min': at.minute, 'sec': at.second}
        client, _ = self.reading({}, GetHddInfo=ok, get_wifi_signal=ok, GetTime=ok, GetEnc=ok, get_battery_info=ok,
                                 get_ports=AsyncMock(return_value={'https': {'enable': True, 'port': 443}, 'rtsp': {'enable': False}}),
                                 hdd_info=[{'format': 1, 'size': 1500, 'capacity': 64000}], hdd_type=lambda _: 'SD', hdd_available=lambda _: True,
                                 wifi_signal=lambda channel: -51 if channel is None else -61, battery_percentage=lambda _: 88,
                                 _time_settings={'Time': clock}, frame_rate=lambda _, s: {'main': 15, 'sub': 7}[s],
                                 bit_rate=lambda _, s: {'main': 4096, 'sub': 160}[s])
        info = {'type': 'made-up', 'hardwareVersion': 'H1', 'firmwareVersion': 'F1', 'serialNumber': 'not for the overview'}
        common = {'type': 'made-up', 'hardwareVersion': 'H1', 'firmwareVersion': 'F1', 'errors': {},
                  'storage': [{'kind': 'SD', 'mounted': True, 'formatted': 1, 'capacity': 64000, 'free': 1500}],
                  'encoding': {'main': {'fps': 15, 'kbps': 4096}, 'sub': {'fps': 7, 'kbps': 160}}}
        wired = await camera.describe(client, info, SPECS['camera1'])
        self.assertIn(wired.pop('clock_offset_seconds'), (88, 89, 90))
        self.assertEqual(wired.pop('clock'), at.isoformat())
        self.assertEqual(wired, common | {'signal': -51, 'ports': {'https': True, 'rtsp': False, 'onvif': None}})
        battery = await camera.describe(client, info, SPECS['camera3'])
        self.assertEqual((battery['signal'], battery['battery']), (-61, 88))
        self.assertNotIn('ports', battery)
        ok.assert_any_await(0)

        client, _ = self.reading({}, GetTime=AsyncMock(side_effect=TimeoutError))
        failed = await camera.describe(client, info, SPECS['camera1'])
        self.assertEqual(failed['errors'], {'ports': 'ApiError', 'storage': 'ApiError', 'signal': 'ApiError', 'clock': 'timeout', 'encoding': 'ApiError'})
        self.assertEqual(failed['type'], 'made-up')

    async def test_settings_of_a_wired_camera(self):
        ok = AsyncMock()

        def detection(body):
            kind = ET.fromstring(body.split('?>')[-1]).findtext('.//type')
            return {'people': '<AiDetectCfg><sensitivity>61</sensitivity><stayTime>2</stayTime><minTargetWidth>5</minTargetWidth></AiDetectCfg>',
                    'other': '<AiDetectCfg><sensitivity>12</sensitivity></AiDetectCfg>'}.get(kind, '<AiDetectCfg/>')

        schedule = '<{0}><enable>1</enable><typeScheduleList><item><type>MD</type><valueTable>{1}</valueTable></item></typeScheduleList></{0}>'
        replies = {
            80: '<VersionInfo><buildDay>build 24010101</buildDay><cfgVersion>C1</cfgVersion><detail>D1</detail><IEClient>7</IEClient></VersionInfo>',
            114: '<Uid><uid>MADEUPUID0000001</uid></Uid>', 197: '<OnlineNewFirmwareInfo><hasNewFirmware>0</hasNewFirmware></OnlineNewFirmwareInfo>',
            393: '<IOTBindInfoList><item><mode>1</mode></item><item><mode>3</mode></item></IOTBindInfoList>',
            104: '<SystemGeneral><osdFormat>YMD</osdFormat><timeFormat>1</timeFormat><loginLock>1</loginLock><lockTime>300</lockTime></SystemGeneral>',
            38: '<Ntp><enable>1</enable><server>ntp.example</server><port>123</port><synchronizeInterval>1440</synchronizeInterval></Ntp>',
            81: schedule.format('Record', '1' * 100 + '0' * 68),
            54: '<RecordCfg><cycle>1</cycle><recordDelayTime>30</recordDelayTime><timeList><time>15</time><time>30</time></timeList></RecordCfg>',
            56: '<Compression><mainStream><gop><cur>2</cur><min>1</min></gop><encoderType>vbr</encoderType></mainStream></Compression>',
            46: '<MD><sensitivityInfoList><sensitivityInfo><beginHour>6</beginHour><beginMinute>5</beginMinute><endHour>18</endHour>'
                '<endMinute>30</endMinute><sensitivity>9</sensitivity></sensitivityInfo></sensitivityInfoList></MD>',
            296: '<DayNightThreshold><stat>day</stat><thresholdval><cur>50</cur><min>1</min><max>100</max></thresholdval></DayNightThreshold>',
            342: detection,
            289: '<FloodlightTask><detectType>people,dog_cat,new_kind</detectType><lightAlarmSchedule><startHour>18</startHour><startMin>0</startMin>'
                 '<endHour>6</endHour><endMin>30</endMin></lightAlarmSchedule></FloodlightTask>',
            76: '<Ip><mask>255.255.255.0</mask></Ip><Dhcp><enable>1</enable></Dhcp>',
            44: '<OsdChannelName><enable>1</enable><topLeftX>65536</topLeftX><topLeftY>1</topLeftY></OsdChannelName>'
                '<OsdDatetime><enable>0</enable><topLeftX>5</topLeftX><topLeftY>6</topLeftY></OsdDatetime>',
            26: '<VideoInput><bright>128</bright></VideoInput><DayNight><mode>auto</mode></DayNight>',
            132: '<VideoInput><bright>100</bright></VideoInput><DayNight><mode>auto</mode></DayNight>',
            52: '<Shelter><enable>1</enable><shelterList><Shelter/><Shelter/></shelterList></Shelter>',
            217: schedule.format('EmailTask', '1' * 168), 219: schedule.format('PushTask', '0' * 168),
            58: '<UserList><User><userName>first</userName><userLevel>1</userLevel></User><User><userName>second</userName></User></UserList>',
            120: '<OnlineUserList><OnlineUser><userName>first</userName><userLevel>1</userLevel><ipAddress>192.0.2.5</ipAddress></OnlineUser></OnlineUserList>',
            93: '<LinkType><type>LAN</type></LinkType>'}
        client, sent = self.reading(
            replies, get_ports=ok, GetHddInfo=ok, GetEnc=ok, GetMdAlarm=ok, get_floodlight=ok, GetAudioCfg=ok, get_status_led=ok,
            _ports={'https': {'enable': True, 'port': 443}, 'rtsp': {'enable': False}}, hdd_type=lambda _: 'SD', hdd_available=lambda _: True,
            hdd_info=[{'format': 1, 'size': 1540, 'capacity': 64060}], frame_rate=lambda *_: 15, bit_rate=lambda *_: 4096, md_sensitivity=lambda _: 41,
            _enc_settings={0: {'mainStream': {'width': 3840, 'height': 2160, 'vType': 'h265', 'frameRate': 15, 'bitRate': 6144, 'audio': 1},
                               'subStream': {'width': 640}}},
            whiteled_mode=lambda _: 1, whiteled_settings=lambda _: {'bright': 70, 'event_on_time': 180},
            _audio_settings={0: {'volume': 55}}, _status_led_settings={0: {'state': 'open'}}, _ir_settings={0: {'state': 'auto'}})
        ok.return_value = {}
        info = {'name': 'Made up', 'type': 'RLC-810WA', 'hardwareVersion': 'H1', 'firmwareVersion': 'F1', 'itemNo': '', 'serialNumber': 'S1'}
        result = await camera.read_settings(client, info, SPECS['camera1'])
        self.assertEqual(result['values'], {
            'name': 'Made up', 'model': 'RLC-810WA', 'hardware': 'H1', 'firmware': 'F1', 'serial': 'S1', 'ip': '192.0.2.77',
            'port_https': True, 'port_https_number': 443, 'port_rtsp': False,
            'sd_mounted': True, 'sd_formatted': True, 'sd_capacity': 64.1, 'sd_free': 1.5,
            'main_size': '3840 × 2160', 'main_codec': 'h265', 'main_fps': 15, 'main_kbps': 6144, 'audio': True,
            'build': 'build 24010101', 'configuration_version': 'C1', 'device_detail': 'D1', 'uid': 'MADEUPUID0000001', 'latest_status': False,
            'smart_link': 2, 'smart_link_modes': '1、3', 'date_format': 'YMD', 'time_format': 1, 'login_lock': True,
            'ntp_enabled': True, 'ntp_server': 'ntp.example', 'ntp_port': 123, 'ntp_interval': 1440,
            'recording': True, 'schedule': {'MD': 100}, 'schedule_hours': {'MD': '1' * 100 + '0' * 68},
            'post_seconds': 30, 'overwrite_mode': 1, 'post_seconds_choices': '15、30', 'main_gop': 2, 'motion_sensitivity': 41,
            'motion_schedule': '06:05〜18:30　感度 9', 'day_night_state': 'day', 'day_night_threshold': 50, 'day_night_threshold_min': 1,
            'day_night_threshold_max': 100, 'people': 61, 'people_delay': 2, 'people_minTargetWidth': 5,
            'light_mode': 1, 'light_brightness': 70, 'light_seconds': 180, 'light_detect_types': '人物、動物、new_kind', 'light_schedule': '18:00〜06:30',
            'net_mask': '255.255.255.0', 'net_dhcp': True, 'osd_name': True, 'osd_time': False, 'osd_name_position': '右上', 'osd_time_position': '位置コード 5, 6',
            'image_day_night': 'auto', 'image_brightness': 128, 'privacy_mask': True, 'privacy_regions': 2, 'audio_volume': 55,
            'status_led': 'open', 'ir_mode': 'auto', 'email': True, 'email_schedule': {'MD': 168}, 'email_schedule_hours': {'MD': '1' * 168},
            'push': True, 'push_schedule': {'MD': 0}, 'push_schedule_hours': {'MD': '0' * 168}, 'users': 'first（管理者）\nsecond（種別未取得）',
            'online_users': 'first（管理者） 192.0.2.5'})
        raw = result['uninterpreted']
        self.assertEqual(raw['device'], {'IEClient': '7'})
        self.assertEqual(raw['detection']['AiDetectCfg[other].sensitivity'], '12')
        self.assertEqual(raw['encoding'], {'mainStream.gop.min': '1', 'mainStream.encoderType': 'vbr'})
        self.assertEqual(raw['remote'], {'LinkType.type': 'LAN'})
        self.assertEqual(raw['image'], {'VideoInput / InputAdvanceCfg': 'bright 100 128'})
        self.assertEqual(result['assessment'], {'abilities': {}, 'template': [], 'invalid': []})
        # What the camera refused is named, and nothing else.
        errors = result['errors']
        self.assertEqual({label for label in errors if not re.fullmatch(r'\w+_\d+', label)},
                         {'signal', 'clock', 'abilities', 'wifi', 'timelapse', 'detection', 'audio_noise', 'siren', 'ftp', 'push_config', 'mail_config', 'ftp_config'})
        self.assertEqual({label for label in errors if re.fullmatch(r'\w+_\d+', label)},
                         {f'{group}_{command}' for group, command, *_ in extra_settings.EXTRA_READS} - {'remote_93'})
        self.assertEqual(set(errors.values()), {'ApiError'})
        # Only commands known to read, each to the right place. The extra ones are not repeated.
        channels = {}
        for command, channel, retry in sent:
            channels.setdefault(command, set()).add(channel)
            if command in {command for _, command, *_ in extra_settings.EXTRA_READS}:
                self.assertEqual(retry, 1, command)
        self.assertEqual({command: places.pop() for command, places in channels.items() if len(places) == 1}, self.READS_OF_A_WIRED_CAMERA)

    # Command and channel. None is the camera as a whole. A change here needs a look at whether the command only reads.
    READS_OF_A_WIRED_CAMERA = {
        **dict.fromkeys((80, 114, 197, 393, 199, 104, 38, 76, 363, 42, 68, 58, 120, 122, 101, 106, 151, 210, 97, 40, 268, 93, 511, 603, 146)),
        **dict.fromkeys((116, 81, 54, 319, 56, 46, 296, 342, 299, 289, 44, 26, 52, 439, 232, 217, 70, 219, 507, 228, 332, 433, 434, 208, 264, 347,
                         10, 574, 132), 0)}

    async def test_settings_of_a_battery_camera(self):
        ok = AsyncMock()
        signals = iter([-10, -10, -63])
        replies = {212: '<rfAlarmCfg><reduceFalseAlarm>1</reduceFalseAlarm><interval>30</interval></rfAlarmCfg>',
                   626: '<BatteryMode><batteryMode>1</batteryMode></BatteryMode>', 601: '<sceneModeCfg><enable>0</enable></sceneModeCfg>',
                   655: '<aiExtendRecord><enable>1</enable></aiExtendRecord>', 76: '<Ip><mask>255.255.255.0</mask></Ip>'}
        client, sent = self.reading(
            replies, get_battery_info=ok, get_wifi_signal=ok, GetPirInfo=ok, get_ports=ok, wifi_signal=lambda _: next(signals),
            battery_percentage=lambda _: 77, battery_temperature=lambda _: 21, battery_status=lambda _: 1, pir_enabled=lambda _: True,
            pir_sensitivity=lambda _: 80, _battery={0: {'voltage': 4000, 'current': -5, 'lowPowerFlag': 0, 'adapterStatus': '', 'somethingElse': 1}})
        with patch.object(camera.asyncio, 'sleep', AsyncMock()) as pause:
            result = await camera.read_settings(client, {'type': 'Argus 3 Ultra'}, SPECS['camera3'])
        self.assertEqual(result['values'], {
            'model': 'Argus 3 Ultra', 'ip': '192.0.2.77', 'battery': 77, 'battery_temp': 21, 'battery_state': 1, 'pir': True, 'pir_sensitivity': 80,
            'pir_reduce_false_alarm': True, 'scene_mode': False, 'ai_extend_record': True, 'net_mask': '255.255.255.0', 'signal': -63})
        pause.assert_awaited_once_with(2)  # -10 is a placeholder. Once Wi-Fi is ready, the camera tells the real value.
        self.assertEqual(result['uninterpreted']['battery'], {'voltage': 4000, 'current': -5, 'lowPower': 0})
        self.assertEqual(result['uninterpreted']['detection'], {'interval': '30'})
        self.assertEqual(result['uninterpreted']['power'], {'batteryMode': '1'})
        self.assertNotIn('signal', result['errors'])
        asked = {command for command, *_ in sent}
        self.assertLessEqual({212, 626, 601, 655, 46}, asked)
        self.assertFalse({197, 296} & asked)
        self.assertIn((76, 0, 3), sent)

        later = iter([None, -63])  # The first question for the signal failed, but it came later.
        client, _ = self.reading({}, get_wifi_signal=AsyncMock(side_effect=[TimeoutError, None]), wifi_signal=lambda _: next(later))
        with patch.object(camera.asyncio, 'sleep', AsyncMock()):
            result = await camera.read_settings(client, {}, SPECS['camera3'])
        self.assertEqual(result['values']['signal'], -63)
        self.assertNotIn('signal', result['errors'])

        client, _ = self.reading({}, get_wifi_signal=ok, wifi_signal=lambda _: -10)
        with patch.object(camera.asyncio, 'sleep', AsyncMock()):
            result = await camera.read_settings(client, {}, SPECS['camera3'])
        self.assertEqual(result['values'], {'ip': '192.0.2.77'})  # Never show the placeholder as a signal.
        self.assertEqual(result['errors']['pir'], 'ApiError')

    async def test_wifi_scan_uses_the_configured_name_and_a_real_signal(self):
        reply = '<Wifi><ssid>home</ssid><udidList>' + ''.join(f'<udid><name>{name}</name><signal>{signal}</signal></udid>' for name, signal in (
            ('home', -60), ('home', -72), ('guest', -40), ('home', 0), ('home', 'x'))) + '</udidList></Wifi>'
        for configured, reports, expected in (('', [-10, -58], ('home', 2, -72, -60, -58)), ('guest', [-55], ('guest', 1, -40, -40, -55)),
                                              ('gone', [-10, -10], ('gone', 0, None, None, None))):
            signals = iter(reports)
            bodies = []
            client, _ = self.reading({116: lambda body: bodies.append(body) or reply}, get_wifi_signal=AsyncMock(), wifi_signal=lambda _: next(signals))
            with self.subTest(configured), patch.object(camera, 'BATTERY_WIFI_SSID', configured):
                result = await camera.scan_battery_wifi(client)
                self.assertEqual(tuple(result[k] for k in ('ssid', 'count', 'min_dbm', 'max_dbm', 'connected_dbm')), expected)
                self.assertIn('<scanAp>1</scanAp>', bodies[0])
        client, _ = self.reading({116: '<Other/>'})
        with self.assertRaises(ValueError):
            await camera.scan_battery_wifi(client)

    async def fetch(self, durations, seconds):
        """Run fetch_clip on made-up packets, after which so many seconds of video have arrived. Returns what was written and printed."""
        written, limits, closed = [], [], []
        media = SimpleNamespace(video_duration=0)

        async def download(*args):
            limits.append(args[:4])
            try:
                for duration in durations:
                    yield duration
            finally:
                closed.append('download')

        async def decode(chunks):
            async for duration in chunks:
                media.video_duration = duration
                yield f'<{duration}>'.encode()
                yield b''

        @asynccontextmanager
        async def writer(path, limit=None):
            limits.append((path.name, limit))
            yield SimpleNamespace(write=written.append, drain=AsyncMock())

        media._decode_mpegts = decode
        client = SimpleNamespace(baichuan=SimpleNamespace(_download_recording=download))
        end = CLIP_START + timedelta(seconds=seconds)
        with patch.object(camera, 'MediaStream', return_value=media), patch.object(camera, 'mp4_writer', writer), \
                patch.object(camera, 'monotonic', side_effect=iter(range(1, 1000))), patch('builtins.print') as shown:
            try:
                await camera.fetch_clip(client, CLIP_START, end, 'sub', self.root / 'clip.mp4')
            finally:
                self.assertEqual(limits, [('clip.mp4', seconds), (0, CLIP_START, end, 'sub')])
                self.assertEqual(closed, ['download'])
        return b''.join(written), [call.args[0] for call in shown.call_args_list]

    async def test_playback_stops_at_the_end_of_the_recording_and_refuses_a_short_one(self):
        written, shown = await self.fetch([5, 10, 19.9, 20, 25], 20)
        self.assertEqual(written, b'<5><10><19.9><20>')  # The next recording follows in the same stream.
        self.assertEqual(shown, [25, 25, 50, 50, 99, 99, 99])
        for seconds, enough in ((20, 17), (4, 3)):  # Up to 3 seconds may be missing, or a quarter of a short one.
            await self.fetch([1, enough], seconds)
            with self.assertRaises(camera.ClipUnavailable):
                await self.fetch([1, enough - 0.1], seconds)
        with self.assertRaises(camera.ClipUnavailable):
            await self.fetch([], 20)

    async def test_playback_leaves_a_file_only_after_success(self):
        folder = self.root / 'output' / 'camera1'
        folder.mkdir(parents=True)
        row = {'start': CLIP_START.isoformat(), 'end': (CLIP_START + timedelta(seconds=20)).isoformat()}
        ticket = 'a1' * 16
        path = self.root / 'playback' / f'{ticket}.mp4'
        used = []

        async def run(*options, problem=None, name=ticket, listed='recordings.json'):
            for old in folder.iterdir():
                old.unlink()
            (folder / listed).write_text(json.dumps({'clips': [row]}))
            used.clear()

            @asynccontextmanager
            async def connect(key):
                used.append(key)
                yield 'client', {}

            def fetcher(kind):
                async def fetch(client, begin, end, *rest):
                    used.append((kind, client, begin, end, *rest[:-1]))
                    rest[-1].write_bytes(b'part')
                    if problem:
                        raise problem
                return fetch

            with patch.object(camera, 'camera', connect), patch.object(camera, 'fetch_clip', fetcher('play')), \
                    patch.object(camera, 'save_clip', fetcher('save')), patch('builtins.print') as shown, \
                    patch('sys.argv', ['camera.py', 'playback', '--camera', 'camera1', '--ticket', name,
                                       '--start', row['start'], '--end', row['end'], *options]):
                code = await camera.main()
            return code, shown.call_args.args[0] if shown.called else None

        end = CLIP_START + timedelta(seconds=20)
        self.assertEqual(await run('--profile', 'main'), (0, 100))
        self.assertEqual(used, ['camera1', ('play', 'client', CLIP_START, end, 'main')])
        self.assertEqual(path.read_bytes(), b'part')
        self.assertEqual(await run(), (1, 'FileExistsError'))  # Never overwrite.
        self.assertEqual((path.read_bytes(), used), (b'part', []))
        path.unlink()
        self.assertEqual(await run('--saving', listed='recordings-saving.json'), (0, 100))
        self.assertEqual(used, ['camera1', ('save', 'client', CLIP_START, end)])
        path.unlink()
        self.assertEqual(await run('--date', '2026-12-24', listed='recordings-2026-12-24.json'), (0, 100))
        path.unlink()
        for problem, expected in ((camera.ClipUnavailable(), 'ClipUnavailable'), (TimeoutError(), 'timeout')):
            self.assertEqual(await run(problem=problem), (1, expected))
            self.assertFalse(path.exists())
        self.assertEqual(await run(problem=asyncio.CancelledError()), (2, None))
        self.assertFalse(path.exists())
        self.assertEqual(await run('--saving'), (1, 'ClipNotIndexed'))
        for name in ('../' + ticket, ticket.upper(), ticket[1:], ''):
            self.assertEqual(await run(name=name), (1, 'ClipUnavailable'))
        self.assertEqual((used, list(path.parent.iterdir())), ([], []))

    def live_camera(self, chunks, stops=True):
        """A camera that sends these chunks. The stand-in decoder makes two frames of each chunk."""
        sent = []

        async def send(cmd_id, body, ch_id, mess_id, retry):
            sent.append((cmd_id, mess_id, re.search(r'<handle>(\d+)</handle><streamType>(\w+)<', body.replace('\n', '')).groups()))
            if cmd_id == 3:
                (key, queue), = client.baichuan._payload_queue.items()
                self.assertEqual(key, (3, mess_id << 8))
                for chunk in chunks:
                    queue.put_nowait(chunk)

        class Decoder:
            forget = camera.LiveMedia.forget
            _pending_len = 0
            audio_codec = None
            video_codec = 'H264'

            def __init__(self):
                self.video_frames = []
                self.frame_us, self.i_frame_indices, self._keyframe_times, self.audio_frames, self.audio_us = ([1] for _ in range(5))
                decoders.append(self)

            def decode_chunk(self, chunk, final):
                assert final is False
                self._pending_len = 9 << 20 if chunk == b'huge' else 0
                self.video_frames += [chunk + b'1', chunk + b'2']

        decoders = []
        client = SimpleNamespace(baichuan=SimpleNamespace(_payload_queue={}, send=send))
        return client, sent, decoders, patch.object(camera, 'LiveMedia', Decoder)

    async def test_live_frames_are_passed_on_once_and_the_stream_is_stopped(self):
        for profile, message in (('main', 0x100), ('sub', 0x101)):
            client, sent, decoders, stand_in = self.live_camera([b'a', b'b', b'', b'late'])
            with stand_in:
                frames = [frame async for frame in camera.live_video(client, profile)]
            self.assertEqual(frames, [('H264', b'a1'), ('H264', b'a2'), ('H264', b'b1'), ('H264', b'b2')])
            stream = (str((message - 0x100) * 256), profile + 'Stream')
            self.assertEqual(sent, [(3, message, stream), (4, message, stream)])
            self.assertEqual(client.baichuan._payload_queue, {})
            # Nothing may pile up during hours of live view. The last picture has an empty stand-in.
            self.assertEqual([getattr(decoders[0], name) for name in (
                'video_frames', 'frame_us', 'i_frame_indices', '_keyframe_times', 'audio_frames', 'audio_us')], [[b''], [0], [], [], [], []])
        for chunks in ([b'x'] * 170, [b'a', b'huge', b'b']):  # The viewer reads too slowly, or the data makes no sense.
            client, sent, _, stand_in = self.live_camera(chunks)
            with stand_in, self.assertRaises(BufferError):
                async for _ in camera.live_video(client, 'sub'):
                    pass
            self.assertEqual([command for command, *_ in sent], [3, 4])

    async def test_live_sound_is_passed_on_from_the_first_picture_and_no_picture_is_left_out(self):
        def picture(time_us, body, key=True):
            return (b'00dc' if key else b'01dc') + b'H264' + struct.pack('<IIII', len(body), 0, time_us, 0) + body + bytes(-len(body) % 8)

        def sound(body, magic=b'05wb'):
            return magic + struct.pack('<HH', len(body), len(body)) + body + bytes(-len(body) % 8)

        # Each on its own, as the camera sends them. The library alone would drop all the sound. With the stand-in for the last
        # picture, it would also drop picture 3, because the clock is about to start again from 0. That takes 71 minutes.
        chunks = [sound(b'early'), picture(9_000_000, b'picture 1'), sound(b'a'), sound(b'b'), picture(9_100_000, b'picture 2', key=False),
                  sound(b'c') + picture(4_290_000_000, b'picture 3') + sound(b'd'), sound(b'e')[:6], sound(b'e')[6:],
                  picture(5_000, b'picture 4'), b'']
        for hear in (True, False):
            client, _, _, _ = self.live_camera(chunks)
            heard = []
            frames = [frame async for _, frame in camera.live_video(client, 'sub', *([heard.append] if hear else []))]
            self.assertEqual(frames, [b'picture 1', b'picture 2', b'picture 3', b'picture 4'])
            self.assertEqual(heard, [b'a', b'b', b'c', b'd', b'e'] if hear else [])
        client, _, _, _ = self.live_camera([picture(1, b'picture'), sound(b'another kind', b'01wb'), b''])
        async for _ in camera.live_video(client, 'sub', lambda _: self.fail('only AAC can be decoded')):
            pass

    async def test_picture_goes_on_when_the_sound_is_stuck_or_fails(self):
        PIPE = 'ReolinkManager-' + '0' * 32

        def decoder(drain):
            made = SimpleNamespace(returncode=None, fed=[], ended=[])
            made.stdin = SimpleNamespace(write=made.fed.append, drain=drain, close=lambda: made.ended.append('close'))
            made.kill = lambda: made.ended.append('kill')
            made.wait = AsyncMock(side_effect=lambda: made.ended.append('wait'))
            return made

        async def frames(client, profile, hear):
            for number in range(200):
                hear(b'sound %d' % number)
                yield 'H264', number
                await asyncio.sleep(0)

        @asynccontextmanager
        async def connect(_):
            yield 'client', {}

        async def stuck():
            await asyncio.Event().wait()

        for name, drain, start, sounds, problem in (
                ('taken', AsyncMock(), None, 200, None),
                ('stuck', stuck, None, 1, None),
                ('viewer closed the pipe', AsyncMock(side_effect=ConnectionResetError), None, 1, 'ConnectionResetError'),
                ('no FFmpeg', AsyncMock(), FileNotFoundError(), 0, 'FileNotFoundError')):
            video, sound = decoder(AsyncMock()), decoder(drain)
            with self.subTest(name), patch.object(camera, 'cancel_when_closed'), patch.object(camera, 'camera', connect), \
                    patch.object(camera, 'live_video', frames), patch.object(camera, 'start_decoder', AsyncMock(return_value=video)), \
                    patch.object(camera, 'start_sound_decoder', AsyncMock(return_value=sound, side_effect=start)) as started, \
                    patch('sys.stderr', StringIO()) as errors:
                with self.assertRaises(EOFError):
                    await asyncio.wait_for(camera.view('camera1', 'sub', PIPE), 5)
                self.assertEqual(video.fed, list(range(200)))
                self.assertEqual(video.ended, ['close', 'kill', 'wait'])
                started.assert_awaited_once_with(PIPE)
                self.assertEqual(len(sound.fed), sounds)
                self.assertEqual(sound.ended, [] if start else ['close', 'kill', 'wait'])
                # The viewer's log tells why there was no sound. The last line without @ stays free for the error code.
                self.assertEqual(errors.getvalue().split(), [f'@sound_{problem}'] if problem else [])

    async def test_view_ends_the_picture_and_the_sound_whatever_happens_meanwhile(self):
        for name in ('the viewer closes', 'the picture cannot be ended'):
            ended, playing, ending, go_on = [], asyncio.Event(), asyncio.Event(), asyncio.Event()

            def decoder(which):
                def close():
                    if which == 'picture' and name == 'the picture cannot be ended':
                        raise RuntimeError

                async def wait():
                    ending.set()
                    await go_on.wait()
                    ended.append(which)

                return SimpleNamespace(returncode=None, kill=lambda: None, wait=wait,
                                       stdin=SimpleNamespace(write=lambda _: None, drain=AsyncMock(), close=close))

            async def start_sound(_):
                playing.set()
                return decoder('sound')

            async def frames(client, profile, hear):
                hear(b'sound')
                yield 'H264', b'picture'
                await playing.wait()

            @asynccontextmanager
            async def connect(_):
                try:
                    yield 'client', {}
                finally:
                    ended.append('logged out')

            with self.subTest(name), patch.object(camera, 'cancel_when_closed'), patch.object(camera, 'camera', connect), \
                    patch.object(camera, 'live_video', frames), patch.object(camera, 'start_sound_decoder', start_sound), \
                    patch.object(camera, 'start_decoder', AsyncMock(return_value=decoder('picture'))):
                task = asyncio.create_task(camera.view('camera1', 'sub', 'ReolinkManager-' + '0' * 32))
                await asyncio.wait_for(ending.wait(), 5)
                if name == 'the viewer closes':
                    task.cancel()
                    for _ in range(9):
                        await asyncio.sleep(0)
                go_on.set()
                with self.assertRaises(asyncio.CancelledError if name == 'the viewer closes' else EOFError):
                    await asyncio.wait_for(task, 5)
                # The log out comes last, when nothing is left that could still write or play.
                self.assertEqual((sorted(ended[:-1]), ended[-1:]),
                                 (['picture', 'sound'] if name == 'the viewer closes' else ['sound'], ['logged out']))

    async def test_sound_reaches_the_pipe_of_the_viewer_without_a_long_wait(self):
        import _winapi
        import msvcrt
        self.small_video('libx264', 'h264')  # Skips the test without FFmpeg.
        tone = subprocess.run([camera.video_tool('ffmpeg'), '-v', 'error', '-f', 'lavfi', '-i', 'sine=frequency=440:duration=2:sample_rate=16000',
                               '-c:a', 'aac', '-f', 'adts', 'pipe:1'], capture_output=True, check=True, timeout=20).stdout
        frames = []
        while tone:
            size = (tone[3] & 3) << 11 | tone[4] << 3 | tone[5] >> 5
            frames.append(tone[:size])
            tone = tone[size:]
        name = f'ReolinkManager-{os.getpid():032x}'
        handle = _winapi.CreateNamedPipe('\\\\.\\pipe\\' + name, 1, 0, 1, 65536, 65536, 0, 0)  # 1: the viewer only reads.
        heard = asyncio.Queue()
        with open(msvcrt.open_osfhandle(handle, os.O_RDONLY), 'rb', buffering=0) as pipe:
            for frame in frames[:20]:  # Less than the 3 seconds that FFmpeg would hold back with its usual probing.
                heard.put_nowait(frame)
            task = asyncio.create_task(camera.send_sound(heard, name))
            try:
                pcm = b''
                async with asyncio.timeout(10):
                    while len(pcm) < 18 * 2048:  # One frame is 1024 samples of 16 bits. FFmpeg keeps up to one, and one more to be safe.
                        try:
                            pcm += await asyncio.to_thread(pipe.read, 4096)
                        except OSError:  # FFmpeg has not opened the pipe yet.
                            await asyncio.sleep(0.02)
            finally:
                task.cancel()
                await asyncio.wait([task])
        self.assertTrue(task.cancelled())
        samples = struct.unpack(f'<{len(pcm) // 2}h', pcm)
        self.assertGreater(max(samples[4096:]), 1000)

    async def test_view_feeds_one_decoder_and_ends_it(self):
        def decoder():
            made = SimpleNamespace(returncode=None, fed=[], ended=[])
            made.stdin = SimpleNamespace(write=made.fed.append, drain=AsyncMock(), close=lambda: made.ended.append('close'))
            made.kill = lambda: made.ended.append('kill')
            made.wait = AsyncMock(side_effect=lambda: made.ended.append('wait'))
            return made

        async def frames(items):
            for item in items:
                yield item

        @asynccontextmanager
        async def connect(_):
            yield 'client', {}
            self.fail('view ends with an error')

        for key, profile, size, items, fed, error in (
                ('camera1', 'sub', '640:360', [('H264', b'1'), ('H264', b'2')], [b'1', b'2'], EOFError),
                ('camera1', 'main', '2560:1440', [('H265', b'1')], [b'1'], EOFError),
                ('camera3', 'sub', '896:512', [('H264', b'1'), ('H265', b'2')], [b'1'], ValueError),
                ('camera1', 'sub', None, [], [], EOFError)):
            made = decoder()
            with self.subTest(key=key, profile=profile, items=items), patch.object(camera, 'cancel_when_closed') as watch, \
                    patch.object(camera, 'camera', connect), patch.object(camera, 'live_video', lambda *_: frames(items)), \
                    patch.object(camera, 'start_decoder', AsyncMock(return_value=made)) as start, self.assertRaises(error):
                await camera.view(key, profile)
            watch.assert_called_once_with()
            self.assertEqual(made.fed, fed)
            if size is None:
                start.assert_not_awaited()
            else:
                start.assert_awaited_once_with(items[0][0], size)
                self.assertEqual(made.ended, ['close', 'kill', 'wait'])

    async def test_decoder_makes_whole_pictures_of_the_asked_size(self):
        for codec, encoder, fmt in (('H264', 'libx264', 'h264'), ('H265', 'libx265', 'hevc')):
            with self.subTest(codec):
                video = self.small_video(encoder, fmt, *(['-x265-params', 'log-level=none'] if codec == 'H265' else []))
                with open(self.root / 'pictures', 'w+b') as output, patch('sys.stdout', SimpleNamespace(buffer=output)):
                    ffmpeg = await camera.start_decoder(codec, '640:360')
                    ffmpeg.stdin.write(video)
                    await ffmpeg.stdin.drain()
                    ffmpeg.stdin.close()
                    self.assertEqual(await asyncio.wait_for(ffmpeg.wait(), 20), 0)
                pictures = (self.root / 'pictures').read_bytes()
                size = 640 * 360 * 3
                self.assertEqual(len(pictures), 20 * size)
                row = pictures[180 * 640 * 3:181 * 640 * 3]  # The middle of the first picture. 4:3 leaves 80 black pixels on each side.
                self.assertLess(max(row[:78 * 3]), 12)
                self.assertLess(max(row[-78 * 3:]), 12)
                self.assertGreater(max(row[82 * 3:-82 * 3]), 100)

    async def test_mp4_keeps_every_picture_and_ends_where_asked(self):
        video = self.small_video('libx264', 'mpegts', '-g', '10', '-bf', '0')
        for limit, pictures in ((None, 20), (1, 10)):
            path = self.root / f'{limit}.mp4'
            async with camera.mp4_writer(path, limit) as mp4:
                mp4.write(video)
                await mp4.drain()
            stream = json.loads(subprocess.run(
                [camera.video_tool('ffprobe'), '-v', 'error', '-count_frames', '-show_entries', 'stream=codec_name,width,height,nb_read_frames',
                 '-of', 'json', path], capture_output=True, check=True, timeout=20).stdout)['streams'][0]
            self.assertEqual((stream['codec_name'], stream['width'], stream['height'], int(stream['nb_read_frames'])), ('h264', 320, 240, pictures))
        with self.assertRaises((camera.ClipUnavailable, ConnectionError)):
            async with camera.mp4_writer(self.root / 'none.mp4') as mp4:
                mp4.write(b'not a video')

    async def test_calendar_stops_after_three_failures_and_never_asks_for_the_future(self):
        folder = self.root / 'output' / 'camera1'
        today = date.today()
        this_month = today.replace(day=1)
        name = lambda offset: camera.shift_month(this_month, offset).strftime('%Y-%m')  # noqa: E731
        client = SimpleNamespace(baichuan=SimpleNamespace(search_vod_days=AsyncMock(side_effect=[[[today, today]], [[]]])))
        result = await camera.recording_calendar(client, folder, camera.shift_month(this_month, -1), 4)
        self.assertEqual(result, {'months': {name(0): [today.isoformat()], name(-1): []}, 'unavailable': [],
                                  'checked': dict.fromkeys((name(0), name(-1)), today.isoformat())})
        asked = [call.args for call in client.baichuan.search_vod_days.await_args_list]
        self.assertEqual([(channel, start.day, start.strftime('%Y-%m')) for channel, start, _ in asked], [(0, 1, name(0)), (0, 1, name(-1))])
        self.assertLessEqual(asked[0][2], datetime.now())
        self.assertEqual(asked[1][2] + timedelta(seconds=1), asked[0][1])  # Up to the last second of the month before.

        first = camera.shift_month(this_month, -2)
        last = camera.shift_month(first, 1) - timedelta(days=1)
        client.baichuan.search_vod_days = AsyncMock(return_value=[[last, first, first - timedelta(days=1), last + timedelta(days=1)]])
        result = await camera.recording_calendar(client, folder, first, 1)
        self.assertEqual(result['months'][name(-2)], [first.isoformat(), last.isoformat()])  # The edges belong to it, not its neighbours.

        (folder / 'recording-days.json').write_text(json.dumps({'months': {name(0): ['old'], name(-5): []},
                                                                    'checked': dict.fromkeys((name(0), name(-5)), today.isoformat())}))
        client.baichuan.search_vod_days = AsyncMock(side_effect=TimeoutError)
        result = await camera.recording_calendar(client, folder, camera.shift_month(this_month, -6), 7)
        self.assertEqual(client.baichuan.search_vod_days.await_count, 3)
        self.assertEqual(sorted(result['unavailable']), sorted(name(offset) for offset in (0, -1, -2, -3, -4, -6)))
        self.assertEqual(result['months'], {name(0): ['old'], name(-5): []})  # What was known stays.

    async def test_update_saves_what_it_got_and_names_what_failed(self):
        @asynccontextmanager
        async def connect(_):
            yield 'client', {}

        folder = self.root / 'output' / 'camera1'
        for failing in (None, 'snapshot', 'recordings'):
            parts = {part: AsyncMock(side_effect=TimeoutError) if part == failing else AsyncMock(return_value={'made': part})
                     for part in ('snapshot', 'recordings')}
            with self.subTest(failing), patch.object(camera, 'camera', connect), \
                    patch.object(camera, 'describe', AsyncMock(side_effect=lambda *_: {'errors': {}})), \
                    patch.object(camera, 'snapshot', parts['snapshot']), patch.object(camera, 'recordings', parts['recordings']):
                result = await camera.inspect_camera('camera1')
                self.assertEqual(result['errors'], {failing: 'timeout'} if failing else {})
                self.assertEqual({part: result.get(part) for part in parts}, {part: None if part == failing else {'made': part} for part in parts})
                self.assertEqual(json.loads((folder / 'summary.json').read_text()), result)
                still = await camera.still_only('camera1')
                self.assertEqual(still, {'errors': {'snapshot': 'timeout'}} if failing == 'snapshot' else {'errors': {}, 'snapshot': {'made': 'snapshot'}})

    def test_every_error_has_its_code(self):
        busy = OSError()
        busy.winerror = 10048
        for error, code in ((camera.CameraConfigError(), 'camera_config'), (camera.CredentialsInvalidError('x'), 'authentication'),
                            (camera.CredentialsFormatError(), 'credentials_file'), (camera.CredentialsUnedited(), 'credentials_unedited'),
                            (camera.WrongDevice(), 'wrong_device'), (camera.MissingIdentity(), 'missing_uid'),
                            (camera.BatteryUnavailable(), 'battery_unavailable'), (busy, 'busy'), (OSError(28, 'full'), 'disk_full'),
                            (ReolinkConnectionError('x'), 'connection'), (BrokenPipeError(), 'connection'), (TimeoutError(), 'timeout'),
                            (camera.UidUnconfirmed(), 'timeout'), (camera.ClipNotIndexed(), 'ClipNotIndexed'), (OSError(13, 'x'), 'PermissionError')):
            self.assertEqual(camera.error_code(error), code)

    async def test_impossible_addresses_are_a_configuration_error(self):
        for address in ('', 'camera.example', '0.0.0.0', '224.0.0.1'):
            with self.subTest(address), patch.dict(camera.CAMERAS, {'camera1': camera.CameraSpec(address)}), \
                    patch.object(camera, 'credentials') as credentials, self.assertRaises(camera.CameraConfigError):
                async with camera.camera('camera1'):
                    pass
            credentials.assert_not_called()

    async def test_still_picture_is_checked_before_it_replaces_the_old_one(self):
        picture = self.small_video('mjpeg', 'image2pipe', '-frames:v', '1', '-pix_fmt', 'yuvj420p')
        path = self.root / 'snapshot.jpg'
        for data, good in ((picture, True), (picture[:2] + picture[-2:], False), (picture[:-2], False)):
            path.write_bytes(b'old')
            client = SimpleNamespace(baichuan=SimpleNamespace(snapshot=AsyncMock(return_value=data)))
            with self.subTest(size=len(data)):
                if good:
                    detail = await camera.snapshot(client, self.root)
                    self.assertEqual((detail['codec_name'], detail['width'], detail['height']), ('mjpeg', 320, 240))
                    self.assertEqual(path.read_bytes(), picture)
                else:
                    with self.assertRaises((ValueError, KeyError, IndexError, subprocess.SubprocessError)):
                        await camera.snapshot(client, self.root)
                    self.assertEqual(path.read_bytes(), b'old')

    def test_video_tool_needs_exactly_one_installation(self):
        with self.assertRaises(FileNotFoundError):
            camera.video_tool('ffmpeg')
        for name in ('ffmpeg-1', 'ffmpeg-2'):
            (self.root / name / 'bin').mkdir(parents=True)
            (self.root / name / 'bin' / 'ffmpeg.exe').touch()
            if name == 'ffmpeg-1':
                self.assertEqual(camera.video_tool('ffmpeg'), str(self.root / 'ffmpeg-1' / 'bin' / 'ffmpeg.exe'))
        with self.assertRaises(FileNotFoundError):
            camera.video_tool('ffmpeg')


if __name__ == '__main__':
    unittest.main()
