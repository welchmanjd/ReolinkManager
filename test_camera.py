"""Local-only regression tests. These never read the user's login file."""
import asyncio
from contextlib import asynccontextmanager, nullcontext
import json
import os
from datetime import datetime, timedelta, timezone
from io import BytesIO
from ipaddress import IPv4Address, IPv4Network
from pathlib import Path
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

import camera
import extra_settings
from reolink_aio.baichuan.util import calc_crc, decrypt_udp_baichuan, encrypt_udp_baichuan
from xml.etree import ElementTree as ET


SPECS = {
    'camera1': camera.CameraSpec('192.0.2.10', 'Camera 1', 'RLC-810WA'),
    'camera2': camera.CameraSpec('192.0.2.11', 'Camera 2', 'RLC-810WA'),
    'camera3': camera.CameraSpec('192.0.2.12', 'Camera 3', 'Argus 3 Ultra', battery=True),
}


CLIP_START = datetime(2026, 12, 24, 9, 32, 5, tzinfo=camera.JST)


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
                        patch.object(camera, 'LOCAL', self.root), patch.object(camera, 'CREDENTIALS', self.root / 'login.txt')):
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
        for action in ('settings', 'wifi-scan'):
            for waking in (True, False):
                left = []
                reached = asyncio.Event()

                async def hang(*_):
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
                        patch.object(camera.os, 'read', lambda _, size: read(read_end, size)), \
                        patch('sys.argv', ['camera.py', action, '--camera', 'camera3', '--watch']):
                    task = asyncio.create_task(camera.main())
                    await asyncio.wait_for(reached.wait(), 5)
                    self.assertFalse(task.done())
                    os.close(write_end)
                    self.assertEqual(await asyncio.wait_for(task, 5), 2)
                    self.assertEqual(left, [True])
                os.close(read_end)

    async def test_large_live_view_logs_out_even_if_no_picture_comes(self):
        """The viewer closes it while the camera sends nothing. Waiting for the next picture could take 6 seconds."""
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
                patch('sys.argv', ['camera.py', 'view', '--camera', 'camera1', '--profile', 'main']):
            task = asyncio.create_task(camera.main())
            await asyncio.wait_for(requested.wait(), 5)
            await asyncio.sleep(0.1)
            self.assertFalse(task.done())
            os.close(write_end)
            self.assertEqual(await asyncio.wait_for(task, 2), 2)
        os.close(read_end)
        # Start and stop of the same stream, and nothing else.
        self.assertEqual([command for command, _ in commands], [3, 4])
        self.assertTrue(all('<streamType>mainStream</streamType>' in body for _, body in commands))
        self.assertEqual(left, ['camera1'])
        self.assertEqual(client.baichuan._payload_queue, {})

    async def test_closing_during_the_cleanup_does_not_cut_it_short(self):
        """The camera ended the stream, or the work was done. The viewer closes while the camera is being left."""
        for action, close_during, expected in (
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

        async def stream(client, profile):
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
            self.assertEqual(asked, [])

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
        now = datetime.now(camera.JST)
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
        start = datetime(2026, 12, 15, 23, 59, 58, tzinfo=camera.JST)
        end = start + timedelta(seconds=20)
        row = {'start': start.isoformat(), 'end': end.isoformat(), 'file': '../ignored'}
        (folder / 'recordings.json').write_text(json.dumps({'clips': [row]}))
        a, b = int(start.timestamp()), int(end.timestamp())
        self.assertEqual(camera.recording_range('camera2', a, b), (start, end))
        for args in [('camera2', a, b + 10), ('camera2', b, a), ('unconfigured', a, b)]:
            with self.assertRaises(camera.ClipUnavailable):
                camera.recording_range(*args)

    def test_recording_being_saved_stays_available_after_the_list_is_updated(self):
        folder = self.root / 'output' / 'camera2'
        folder.mkdir(parents=True)
        end = CLIP_START + timedelta(seconds=20)
        # The viewer writes these times without fractions of a second.
        row = {'start': '2026-12-24T09:32:05+09:00', 'end': '2026-12-24T09:32:25+09:00'}
        (folder / 'recordings-saving.json').write_text(json.dumps({'clips': [row]}))
        (folder / 'recordings.json').write_text('{"clips": []}')
        epochs = int(CLIP_START.timestamp()), int(end.timestamp())
        self.assertEqual(camera.recording_range('camera2', *epochs, saving=True), (CLIP_START, end))
        with self.assertRaises(camera.ClipNotIndexed):
            camera.recording_range('camera2', *epochs)

    async def test_history_keeps_recent_index_and_uses_selected_jst_day(self):
        folder = self.root / 'output' / 'camera3'
        folder.mkdir(parents=True)
        recent = folder / 'recordings.json'
        recent.write_text('{"clips": []}')
        start = datetime(2026, 12, 16, 0, 0, 0, tzinfo=camera.JST)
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
        epochs = (int(start.timestamp()), int(end.timestamp()))
        self.assertEqual(camera.recording_range('camera3', *epochs, start.date()), (start, end))
        with self.assertRaises(camera.ClipUnavailable):
            camera.recording_range('camera3', *epochs)

    async def test_recording_calendar_reuses_cached_month_and_reports_failed_month(self):
        folder = self.root / 'output' / 'camera3'
        folder.mkdir(parents=True)
        path = folder / 'recording-days.json'
        path.write_text(json.dumps({'months': {'2026-10': ['2026-10-15']}}))
        first = datetime(2026, 9, 1, tzinfo=camera.JST).date()
        hit = datetime(2026, 11, 8, tzinfo=camera.JST).date()
        fake = AsyncMock()
        fake.baichuan.search_vod_days.side_effect = [[[hit]], []]
        result = await camera.recording_calendar(fake, folder, first, 3)
        self.assertEqual(result['unavailable'], ['2026-09'])
        self.assertEqual(result['months'], {'2026-10': ['2026-10-15'], '2026-11': ['2026-11-08']})
        self.assertEqual(json.loads(path.read_text())['months'], result['months'])
        self.assertEqual([call.args[1].month for call in fake.baichuan.search_vod_days.await_args_list], [11, 9])


if __name__ == '__main__':
    unittest.main()
