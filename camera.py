# SPDX-License-Identifier: MIT
# Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
# Parts are adapted from reolink_aio, Copyright (c) 2023 starkillerOG, MIT License. See THIRD_PARTY_NOTICES.md.
"""Local, read-only client for the Reolink cameras listed in .local/cameras.json."""
# To use a part of this file in another program, copy the part instead of importing this file. An import reads
# .local/cameras.json and turns off logging in the whole process. README.en.md lists parts to copy and what they need.
import argparse
import asyncio
import ctypes
import errno
from contextlib import aclosing, asynccontextmanager, suppress
from dataclasses import dataclass
from datetime import date, datetime, time, timedelta, timezone
from ipaddress import IPv4Address, IPv4Interface, AddressValueError
import json
import logging
import os
from pathlib import Path
import re
import socket
from socket import AF_INET, IPPROTO_UDP
import struct
import subprocess
import sys
from tempfile import NamedTemporaryFile, TemporaryFile
import threading
from time import monotonic
from xml.etree import ElementTree as ET

from reolink_aio.api import Host, ConnectionEnum
from reolink_aio.baichuan import udp_protocol as udp, xmls
from reolink_aio.baichuan.media_decoder import MAGIC_AUDIO, MAGIC_STREAM_HEADER, MAGIC_VIDEO, MAGICS, MediaStream
from reolink_aio.exceptions import CredentialsInvalidError, ReolinkConnectionError, ReolinkError
from reolink_aio.utils import reolink_time_to_datetime

ROOT = Path(__file__).resolve().parent
sys.path.append(str(ROOT))  # The viewer starts Python in isolated mode, which leaves out this folder.
import extra_settings  # noqa: E402

LOCAL = ROOT / '.local'
# Models tested with this program, and whether each one runs on a battery. Keep in step with CameraService.cs.
SUPPORTED_MODELS = {'RLC-810WA': False, 'Argus 3 Ultra': True}
FFMPEG_DRIVE_FULL = (1 << 32) - errno.ENOSPC  # Its exit code is the error number below zero, which Windows shows like this.
BATTERY_PORT = 48217  # PC side only. Each further battery camera uses the next port.
# A sleeping battery camera can take a long time to answer: 6 s and 52 s were measured on the same camera.
WAKE_LIMIT = 120  # seconds of trying before giving up
WAKE_ATTEMPT = 12  # seconds for one connection attempt
WAKE_PAUSE = 2  # seconds between attempts
EVERYONE = '255.255.255.255'  # the broadcast address: every device on the home network
WIRED_PORT = 2018  # Wired cameras answer the UDP greeting on this port, battery cameras on 2015.
SWEEP_FIRST, SWEEP_EVERY = 3, 6  # seconds until a battery camera is also greeted at every address, and between rounds
SWEEP_LARGEST = 1024  # addresses. A larger network is not greeted one address at a time.
SEARCH_LIMIT = 5  # seconds of looking for a wired camera, which answers at once


@dataclass(frozen=True)
class CameraSpec:
    ip: str
    name: str = ''  # An empty name or model is not compared with the device.
    model: str = ''
    battery: bool = False
    port: int = BATTERY_PORT


def load_camera_config():
    try:
        config = json.loads((LOCAL / 'cameras.json').read_text(encoding='utf-8-sig'))
        return config if isinstance(config, dict) else {}
    except (OSError, ValueError):
        return {}


def configured_cameras(config):
    """Read any number of cameras, in any order. Their keys also name local files."""
    entries = config.get('cameras')
    cameras = {}
    port = BATTERY_PORT
    for key, entry in entries.items() if isinstance(entries, dict) else ():
        if not re.fullmatch('[A-Za-z0-9_-]{1,32}', key) or not isinstance(entry, dict):
            continue
        ip, name, model = (str(entry.get(field) or '').strip() for field in ('ip', 'name', 'model'))
        battery = entry.get('battery')
        if not isinstance(battery, bool):
            battery = SUPPORTED_MODELS.get(model, False)
        cameras[key] = CameraSpec(ip, name, model, battery, port)
        port += battery
    return cameras


CAMERA_CONFIG = load_camera_config()
CAMERAS = configured_cameras(CAMERA_CONFIG)
# Plain-text login file, used only when .local/credentials.json has no login for the camera.
CREDENTIALS = ROOT / str(CAMERA_CONFIG.get('credentials_file') or 'credentials.txt')
BATTERY_WIFI_SSID = CAMERA_CONFIG.get('battery_wifi_ssid') or ''
# The two lines to read from it: the placeholder in credentials.example.txt, the way it is written there, and the older way.
LOGIN_LINES = (('ID', (r'^User name(?: / ユーザー名)?: "([^\r\n]+)"[ \t]*$', r'ユーザー名は「([^\r\n]+)」[。 \t]*$')),
               ('PASSWORD', (r'^Password(?: / パスワード)?: "([^\r\n]+)"[ \t]*$', r'パスワードは「([^\r\n]+)」[。 \t]*$')))
# What can be wrong with the login. Keep in step with LoginProblem in CameraService.cs. Only these names are reported.
LOGIN_PROBLEMS = ('missing', 'encoding', 'unreadable', 'user_line', 'password_line', 'both_lines', 'user_twice', 'password_twice', 'json')
# Device responses, identifiers, credentials and images must never reach the log.
logging.disable(logging.CRITICAL)


class CredentialsFormatError(Exception):
    """The login cannot be read. The argument is one of LOGIN_PROBLEMS, for the viewer and its log."""


class CredentialsUnedited(Exception):
    """The login file still has the placeholders of the example. They must not be tried on a camera."""


class CameraConfigError(Exception):
    pass


class WrongDevice(Exception):
    pass


class UidUnconfirmed(TimeoutError):
    """The camera let us in, but did not tell its UID, although it did on an earlier connection."""


class MissingIdentity(Exception):
    pass


class BatteryUnavailable(Exception):
    pass


def valid_uid(value):
    return isinstance(value, str) and re.fullmatch('[A-Z0-9]{16}', value) is not None


def stored_uid(key):
    """The UID in the camera's own file, or None. The program writes this file itself for a wired camera."""
    try:
        uid = (LOCAL / f'{key}.uid').read_text(encoding='utf-8-sig').strip()
    except (OSError, UnicodeError):
        return None
    return uid if valid_uid(uid) else None


def battery_uid(key):
    uid = stored_uid(key)
    if uid is None:
        raise MissingIdentity
    return uid


def known_address(key, spec):
    """Where the camera was last found, or its address in cameras.json. A corrected cameras.json takes precedence."""
    try:
        saved = json.loads((LOCAL / f'{key}.address').read_text(encoding='utf-8'))
        if saved['configured'] == spec.ip:
            return str(IPv4Address(saved['found']))
    except (OSError, ValueError, KeyError, TypeError):
        pass
    return spec.ip


def remember_address(key, spec, address):
    """Each camera has its own file, because the viewer runs this program for several cameras at once."""
    if address != known_address(key, spec):
        with suppress(OSError):
            save_local(LOCAL / f'{key}.address', json.dumps({'configured': spec.ip, 'found': address}).encode())


def stored_login(entry):
    login = entry.get('username'), entry.get('password')
    if not all(isinstance(value, str) and value for value in login):
        raise CredentialsFormatError('json')
    return login


def credentials(key):
    """Use the camera's own login if there is one, then the shared one.

    An incomplete entry is an error. The shared password must not reach a camera that has its own.
    """
    stored = LOCAL / 'credentials.json'
    if stored.is_file():
        try:
            logins = json.loads(stored.read_text(encoding='utf-8-sig'))
        except (OSError, ValueError):
            raise CredentialsFormatError('json') from None
        own = logins.get('cameras', {}) if isinstance(logins, dict) else None
        if not isinstance(own, dict) or not isinstance(own.get(key, {}), dict):
            raise CredentialsFormatError('json')
        if key in own:
            return stored_login(own[key])
        if 'username' in logins or 'password' in logins:
            return stored_login(logins)
    try:
        data = CREDENTIALS.read_text(encoding='utf-8-sig')
    except FileNotFoundError:
        raise CredentialsFormatError('missing') from None
    except UnicodeError:
        raise CredentialsFormatError('encoding') from None
    except (OSError, ValueError):
        raise CredentialsFormatError('unreadable') from None
    lines, unedited = [], False
    for placeholder, patterns in LOGIN_LINES:
        as_in_example, older = (re.findall(pattern, data, re.MULTILINE) for pattern in patterns)
        lines.append(as_in_example + older)
        unedited |= as_in_example == [placeholder]  # In the older way, the same word is a real login.
    users, passwords = lines
    if not users or not passwords:
        raise CredentialsFormatError('password_line' if users else 'user_line' if passwords else 'both_lines')
    if len(users) > 1 or len(passwords) > 1:
        raise CredentialsFormatError('user_twice' if len(users) > 1 else 'password_twice')
    if unedited:
        raise CredentialsUnedited
    return users[0], passwords[0]


def report(stage):
    """Tell the viewer how far this got: connecting, waiting for a battery camera to wake up, connected or ready.

    Connected means that the camera answered. Ready is after the login and the check of its name and model. For a wired
    camera, connected is reported only if the login fails, and searching if it is then looked for by its UID.
    These lines start with @, so the viewer can tell them from the error code, which comes last.
    """
    print(f'@{stage}', file=sys.stderr, flush=True)


def explain(exc):
    """Report the kinds of the errors behind this one, for the viewer's log. Returns the error code.

    Only names and numbers. The texts of the errors can hold an address.
    """
    kinds, seen = [], exc
    while seen is not None and len(kinds) < 4:
        number = next((value for name in ('rspCode', 'winerror', 'errno')
                       if isinstance(value := getattr(seen, name, None), int)), None)
        problem = seen.args[0] if isinstance(seen, CredentialsFormatError) and seen.args else None
        kinds.append(type(seen).__name__ + (f'={problem}' if problem in LOGIN_PROBLEMS else '')
                     + ('' if number is None else f':{number}'))
        seen = seen.__cause__ or seen.__context__
    report('failed ' + '<'.join(kinds))
    return error_code(exc)


# From here to find_by_uid: finding a camera by its UID. To copy this part, also take EVERYONE, WIRED_PORT, the three SWEEP
# constants, SEARCH_LIMIT and the imports that it uses. It runs on Windows only, because it calls ctypes.windll. It also
# replaces internal methods of reolink_aio. It was tried with version 0.23.4 only, and may fail with another one.
# UidConnection is adapted from that library, so keep THIRD_PARTY_NOTICES.md with a copy.
def keep_receiving(sock):
    """Do not let another device's 'nothing listens on this port' end the receiving.

    The last known address can belong to another device by now. Its refusal would be reported as an error of this
    socket, and asyncio on Windows then stops reading, so the camera's own answer would never arrive.
    """
    off, returned = ctypes.c_ulong(0), ctypes.c_ulong()
    for option in (0x9800000C, 0x9800000F):  # SIO_UDP_CONNRESET, SIO_UDP_NETRESET
        ctypes.windll.ws2_32.WSAIoctl(ctypes.c_size_t(sock.fileno()), ctypes.c_ulong(option), ctypes.byref(off),
                                      ctypes.sizeof(off), None, 0, ctypes.byref(returned), None, None)


def pc_networks():
    """The networks this PC is on, with the sizes that Windows uses. Only reads; sends nothing."""
    entry = 76  # bytes of INTERFACE_INFO: flags, then address, broadcast address and network mask in 24 bytes each
    buffer, used = ctypes.create_string_buffer(entry * 64), ctypes.c_ulong()
    with socket.socket(AF_INET, socket.SOCK_DGRAM) as probe:
        if ctypes.windll.ws2_32.WSAIoctl(ctypes.c_size_t(probe.fileno()), ctypes.c_ulong(0x4004747F), None, 0, buffer,
                                         len(buffer), ctypes.byref(used), None, None):  # SIO_GET_INTERFACE_LIST
            return set()
    networks = set()
    for start in range(0, used.value, entry):
        row = buffer.raw[start:start + entry]
        with suppress(ValueError):
            network = IPv4Interface(f'{socket.inet_ntoa(row[8:12])}/{socket.inet_ntoa(row[56:60])}').network
            # Not the PC itself, not an adapter without a real address, and not a VPN that links only two devices.
            if row[0] & 1 and network.prefixlen <= 30 and not (network.is_loopback or network.is_link_local or network.is_unspecified):
                networks.add(network)
    return networks


def home_network(address):
    """The network to look for a camera on: the one its last known address is in, or else the only one there is.

    After the router was replaced, the last known address is in none of them. If the PC is then on several networks,
    for example with a VPN, it is not clear which one is the home network. The answer is None.
    """
    networks = pc_networks()
    around = [network for network in networks if IPv4Address(address) in network]
    if around:
        return max(around, key=lambda network: network.prefixlen)
    return next(iter(networks)) if len(networks) == 1 else None


class UidProtocol(udp.BaichuanUdpClientProtocol):
    """Notes which address answered the greeting."""
    answered_from = None

    def datagram_received(self, data, addr):
        greetings = [future for (cmd_id, _), future in self.receive_futures.items() if cmd_id == -1 and not future.done()]
        super().datagram_received(data, addr)
        if any(future.done() and not future.cancelled() and future.exception() is None for future in greetings):
            self.answered_from = addr[0]


class UidConnection(udp.BaichuanUdpConnection):
    """A UDP connection to the camera with this UID, wherever it is on the home network.

    The greeting goes to every device, and only the camera with the UID in it answers. The connection continues with
    the address that answered. So it survives a new IP address. It also needs no Windows Firewall rule: Windows lets
    the answer to a broadcast in, but not an answer to one address that comes from another port than the greeting used.
    The last known address is greeted as well, for networks that do not pass broadcasts on.

    A sleeping battery camera reacts to a greeting to its own address within about 2 seconds, but took 40 to 80 seconds
    to notice a broadcast. If it does not answer soon, every address on the home network is therefore greeted in turn,
    unless it is not clear which network that is, or it is very large.
    """
    sweep = False

    async def _create_connection(self):
        transport, protocol = await self._loop.create_datagram_endpoint(
            lambda: UidProtocol(self._loop, self._host, self.drop_connection(), self.received_ack,
                                self._push_callback, self._close_callback),
            local_addr=('0.0.0.0', self._local_port), family=AF_INET, proto=IPPROTO_UDP, allow_broadcast=True)
        self._local_port = transport.get_extra_info('sockname')[1]
        keep_receiving(transport.get_extra_info('socket'))
        return transport, protocol

    def _greet(self, data):
        # On a PC with several networks, such as a VPN, Windows sends EVERYONE to only one of them. The broadcast address
        # of the home network goes to the right one.
        network = home_network(self._host)
        nearby = [str(network.broadcast_address)] if network else []
        for address in dict.fromkeys((EVERYONE, *nearby, self._host)):
            for port in (udp.UDP_CONNECT_PORT, WIRED_PORT):
                self._transport.sendto(data, (address, port))

    def _write(self, data, cmd_id=None, full_mess_id=None):
        if self._transport is not None and data[:4].hex() == udp.MAGIC_UDP_CON and not self.udp_connected:
            self._greet(data)
        else:
            super()._write(data, cmd_id, full_mess_id)

    async def _resend_udp_con(self, mess, trans_id):
        next_sweep = monotonic() + SWEEP_FIRST
        while True:
            await asyncio.sleep(udp.UDP_CON_RESEND_INTERVAL)
            if self._transport is None:
                return
            self._greet(mess)
            if self.sweep and monotonic() >= next_sweep:
                next_sweep = monotonic() + SWEEP_EVERY
                network = home_network(self._host)
                if network and network.num_addresses <= SWEEP_LARGEST:
                    for address in network.hosts():
                        self._transport.sendto(mess, (str(address), udp.UDP_CONNECT_PORT))

    async def connect(self):
        await super().connect()
        if self._protocol.answered_from:
            self._host = self._protocol._host = self._protocol.answered_from

    async def close(self):
        """Say goodbye, and let it leave this PC before closing.

        asyncio on Windows never finishes closing a UDP socket that is still sending. The port would stay in use, and
        the library would wait 5 seconds for it.
        """
        if self.udp_connected:
            goodbye = xmls.UDP_DISCONNECT_XML.format(client_id=self._protocol.client_id, host_id=self._protocol.host_id)
            self._transport.sendto(self._construct_udp_mess(goodbye)[0], (self._host, self._port))
            self._protocol.client_id = None  # The library does not say goodbye again.
        if self._transport is not None:
            await asyncio.sleep(0.05)
        await super().close()

    @property
    def address(self):
        return self._host


async def find_by_uid(uid, address):
    """Ask the home network where the camera with this UID is. Logs in to nothing. Returns None without an answer."""
    connection = UidConnection(address, uid=uid)
    try:
        async with asyncio.timeout(SEARCH_LIMIT):
            await connection.connect()
        return connection.address
    except (ReolinkError, OSError, TimeoutError):
        return None
    finally:
        with suppress(Exception):
            async with asyncio.timeout(3):
                await connection.close()


async def wake(bc):
    """Connect to a battery camera, trying again until it wakes up or WAKE_LIMIT runs out."""
    report('connecting')
    started = monotonic()
    left = WAKE_LIMIT
    while True:
        try:
            async with asyncio.timeout(min(WAKE_ATTEMPT, left)):
                await bc._connect_if_needed()
            report('connected')
            return
        except (ReolinkConnectionError, TimeoutError) as exc:
            if getattr(exc.__cause__, 'winerror', 0) == 10048:
                raise exc.__cause__
            left = WAKE_LIMIT - (monotonic() - started)
            if left < 1:
                raise BatteryUnavailable from None
        report('waiting')
        # Near the limit, pause for less, so that one more short attempt uses the time that is left.
        pause = min(WAKE_PAUSE, left / 2)
        await asyncio.sleep(pause)
        left -= pause


def error_code(exc):
    if isinstance(exc, CameraConfigError):
        return 'camera_config'
    if isinstance(exc, CredentialsInvalidError):
        return 'authentication'
    if isinstance(exc, CredentialsFormatError):
        return 'credentials_file'
    if isinstance(exc, CredentialsUnedited):
        return 'credentials_unedited'
    if isinstance(exc, WrongDevice):
        return 'wrong_device'
    if isinstance(exc, MissingIdentity):
        return 'missing_uid'
    if isinstance(exc, BatteryUnavailable):
        return 'battery_unavailable'
    if isinstance(exc, OSError) and getattr(exc, 'winerror', 0) == 10048:
        return 'busy'
    if isinstance(exc, OSError) and exc.errno == errno.ENOSPC:
        return 'disk_full'
    if isinstance(exc, (ReolinkConnectionError, ConnectionError)):
        return 'connection'
    if isinstance(exc, TimeoutError):
        return 'timeout'
    return type(exc).__name__


async def to_the_end(cleanup):
    """Finish a cleanup even if the viewer closes meanwhile. That cancels this task, but only once."""
    task = asyncio.create_task(cleanup)
    try:
        await asyncio.shield(task)
    except asyncio.CancelledError:
        await task
        raise


async def leave(client, battery):
    async def log_out():
        with suppress(Exception):
            async with asyncio.timeout(6):
                bc = client.baichuan
                await client.logout()
                if battery and bc._connection is not None and bc._connection.connection_open:
                    await bc._connection.close()

    await to_the_end(log_out())


async def log_in(client, spec):
    bc = client.baichuan
    try:
        async with asyncio.timeout(13):
            await bc.login()
            info = await bc.get_info()
    except Exception:
        # The login opens a wired connection too. This tells which of the two failed.
        if not spec.battery and getattr(getattr(bc, '_connection', None), '_transport', None) is not None:
            report('connected')
        raise
    if (spec.model and info.get('type') != spec.model) or (spec.name and info.get('name') not in (None, '', spec.name)):
        raise WrongDevice
    return info


async def open_battery(key, spec, login):
    client = Host(spec.ip, *login, bc_only=True, bc_connection=ConnectionEnum.udp, bc_port=9000, uid=battery_uid(key))
    bc = client.baichuan
    try:
        # Each battery camera has its own local port, so a second connection to the same camera is noticed.
        bc._connection = UidConnection(known_address(key, spec), spec.port, bc._push_callback, bc._close_callback, uid=client.uid)
        bc._connection.sweep = True
        await wake(bc)
        info = await log_in(client, spec)
        remember_address(key, spec, bc._connection.address)
        return client, info
    except BaseException:
        await leave(client, battery=True)
        raise


async def open_wired(address, spec, login, uid, confirmed=False):
    """Log in at this address, and make sure that it is the camera with this UID.

    Two cameras of the same model can swap addresses, so the UID is compared on every connection. A camera that has
    never told its UID is accepted. One that did before has to tell it again, unless a search confirmed the address.
    """
    client = Host(address, *login, bc_only=True, bc_connection=ConnectionEnum.tcp, bc_port=9000)
    try:
        info = await log_in(client, spec)
        with suppress(Exception):
            async with asyncio.timeout(2):
                await client.baichuan.get_uid()
        actual = client.uid if valid_uid(client.uid) else None
        if uid and actual and actual != uid:
            raise WrongDevice
        if uid and not actual and not confirmed:
            raise UidUnconfirmed
        return client, info, actual
    except BaseException:
        await leave(client, battery=False)
        raise


async def connect_wired(key, spec, login):
    """Use the known address. Only if that fails, look for the camera by the UID saved from an earlier connection."""
    uid, address = stored_uid(key), known_address(key, spec)
    report('connecting')
    try:
        client, info, actual = await open_wired(address, spec, login, uid)
    except (ReolinkError, OSError, TimeoutError, WrongDevice) as e:
        if uid:
            report('searching')
        found = await find_by_uid(uid, address) if uid else None
        # Only the camera with this UID answers the search. So an answer from the same address confirms that one.
        confirmed = found == address and isinstance(e, UidUnconfirmed)
        if found is None or found == address and not confirmed:
            raise
        client, info, _ = await open_wired(found, spec, login, uid, confirmed)
        remember_address(key, spec, found)
        return client, info
    if uid is None and actual:
        with suppress(OSError):
            save_local(LOCAL / f'{key}.uid', actual.encode())
    return client, info


@asynccontextmanager
async def camera(key):
    spec = CAMERAS[key]
    try:
        address = IPv4Address(spec.ip)
    except AddressValueError:
        raise CameraConfigError from None
    if address.is_unspecified or address.is_multicast:
        raise CameraConfigError
    client, info = await (open_battery if spec.battery else connect_wired)(key, spec, credentials(key))
    try:
        report('ready')
        yield client, info
    finally:
        await leave(client, spec.battery)


async def describe(client, info, spec):
    bc = client.baichuan
    result = {k: info.get(k) for k in ('type', 'hardwareVersion', 'firmwareVersion')}
    result['errors'] = {}
    signal_channel = 0 if spec.battery else None
    queries = [('storage', bc.GetHddInfo), ('signal', lambda: bc.get_wifi_signal(signal_channel)),
               ('clock', bc.GetTime), ('encoding', lambda: bc.GetEnc(0))]
    if spec.battery:
        queries.insert(0, ('battery', lambda: bc.get_battery_info(0)))
    else:
        queries.insert(0, ('ports', bc.get_ports))
    for label, func in queries:
        try:
            async with asyncio.timeout(7):
                data = await func()
            if label == 'ports':
                result[label] = {k: data.get(k, {}).get('enable') for k in ('https', 'rtsp', 'onvif')}
            elif label == 'storage':
                result[label] = [{'kind': client.hdd_type(n), 'mounted': client.hdd_available(n),
                                  'formatted': disk.get('format'), 'capacity': disk.get('capacity'), 'free': disk.get('size')}
                                 for n, disk in enumerate(client.hdd_info)]
            elif label == 'signal':
                result[label] = client.wifi_signal(signal_channel)
            elif label == 'battery':
                result[label] = client.battery_percentage(0)
            elif label == 'clock':
                # Not client.time(): there the difference from the PC is reversed.
                observed = reolink_time_to_datetime(client._time_settings['Time'])
                offset = round((observed - datetime.now()).total_seconds())
                result[label] = observed.isoformat(timespec='seconds')
                result['clock_offset_seconds'] = offset if abs(offset) >= 10 else 0
            elif label == 'encoding':
                result[label] = {s: {'fps': client.frame_rate(0, s), 'kbps': client.bit_rate(0, s)}
                                 for s in ('main', 'sub')}
        except Exception as e:
            result['errors'][label] = error_code(e)
    return result


def save_local(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    with NamedTemporaryFile(dir=path.parent, delete=False) as tmp:
        try:
            tmp.write(data)
            tmp.close()
            Path(tmp.name).replace(path)
        finally:
            tmp.close()
            Path(tmp.name).unlink(missing_ok=True)


def video_tool(name):
    paths = list(ROOT.glob('ffmpeg-*/bin/' + name + '.exe'))
    if len(paths) != 1:
        raise FileNotFoundError
    return str(paths[0])


def probe(data, fmt):
    cmd = [video_tool('ffprobe'), '-v', 'error', '-protocol_whitelist', 'pipe',
           '-f', fmt, '-count_frames', '-show_entries',
           'stream=codec_name,width,height,nb_read_frames', '-of', 'json', 'pipe:0']
    proc = subprocess.run(cmd, input=data, capture_output=True, timeout=15,
                          creationflags=subprocess.CREATE_NO_WINDOW, check=True)
    stream = json.loads(proc.stdout)['streams'][0]
    if proc.stderr or int(stream['nb_read_frames']) <= 0:
        raise ValueError
    return stream


async def snapshot(client, folder):
    image = await client.baichuan.snapshot(0, snapType='main')
    if not image.startswith(b'\xff\xd8') or not image.endswith(b'\xff\xd9'):
        raise ValueError
    detail = await asyncio.to_thread(probe, image, 'mjpeg')
    save_local(folder / 'snapshot.jpg', image)
    return detail


def camera_time(moment):
    """A time of a recording as the camera's own clock shows it, which is also how the camera is asked for it.

    Never convert it to another time zone. The library knows the zone of the camera only in some cases, and can have
    the wrong days for daylight saving time. What is today comes from the clock of the PC, on the same network.
    """
    return moment.replace(tzinfo=None)


async def recordings(client, folder, hours=24, day=None):
    end = datetime.now().replace(microsecond=0)
    start = end - timedelta(hours=hours)
    destination = folder / 'recordings.json'
    if day is not None:
        start = datetime.combine(day, time.min)
        end = min(end, start + timedelta(days=1, seconds=-1))
        destination = folder / f'recordings-{day.isoformat()}.json'
    clips = await client.baichuan.search_vod_files(0, start, end, 'main')
    rows = [{'start': camera_time(c.start_time).isoformat(), 'end': camera_time(c.end_time).isoformat(),
             'seconds': int(c.duration.total_seconds()), 'bytes': c.size, 'file': c.file_name}
            for c in sorted(clips, key=lambda c: c.start_time, reverse=True)
            if day is None or c.start_time.date() == day]
    meta = {'start': start.isoformat(), 'end': end.isoformat(), 'count': len(rows)}
    save_local(destination, json.dumps(dict(meta, clips=rows), indent=2).encode())
    return meta


def shift_month(day, offset):
    year, month = divmod(day.year * 12 + day.month - 1 + offset, 12)
    return date(year, month + 1, 1)


async def recording_calendar(client, folder, first_month, month_count):
    """List the days with recordings, also of the months asked for earlier. checked tells when each month was asked for.

    The viewer decides when to ask again. Files of earlier versions have no checked.
    """
    now = datetime.now()
    path = folder / 'recording-days.json'
    try:
        stored = json.loads(path.read_bytes())
        months, checked = stored['months'], stored.get('checked', {})
    except (OSError, ValueError, KeyError):
        months, checked = {}, {}
    unavailable = []
    for offset in range(month_count - 1, -1, -1):
        month = shift_month(first_month, offset)
        if month > now.date():
            continue
        month_key = month.strftime('%Y-%m')
        start = datetime.combine(month, time.min)
        end = min(now, datetime.combine(shift_month(month, 1), time.min) - timedelta(seconds=1))
        try:
            async with asyncio.timeout(5):
                result = await client.baichuan.search_vod_days(0, start, end)
            if not result:
                raise ValueError('missing month response')
            months[month_key] = sorted({d.isoformat() for calendar in result for d in calendar if start.date() <= d <= end.date()})
            checked[month_key] = now.date().isoformat()
            save_local(path, json.dumps({'months': months, 'checked': checked}, indent=2).encode())
        except Exception as e:
            explain(e)
            unavailable.append(month_key)
            if len(unavailable) >= 3:
                # Keep the requested range explicit even when a device stops answering.
                unavailable.extend(shift_month(first_month, i).strftime('%Y-%m') for i in range(offset)
                                   if shift_month(first_month, i).strftime('%Y-%m') not in months)
                break
    return {'months': months, 'checked': checked, 'unavailable': unavailable}


async def read_settings(client, info, spec):
    bc = client.baichuan
    result = {'checked_at': datetime.now().astimezone().isoformat(timespec='seconds'),
              'values': {}, 'errors': {}, 'uninterpreted': {}}
    values = result['values']
    overview = await describe(client, info, spec)
    result['errors'].update(overview['errors'])

    for field, source in [('name', 'name'), ('model', 'type'), ('hardware', 'hardwareVersion'),
                          ('firmware', 'firmwareVersion'), ('item_number', 'itemNo'), ('serial', 'serialNumber')]:
        if value := info.get(source):
            values[field] = value
    values['ip'] = getattr(bc._connection, '_host', spec.ip)  # Where the camera answered, which can differ from cameras.json.
    for field in ('signal', 'battery', 'clock', 'clock_offset_seconds'):
        if overview.get(field) is not None:
            values[field] = overview[field]
    if spec.battery:
        try:
            async with asyncio.timeout(7):
                await bc.get_ports()
        except Exception as exc:
            result['errors']['ports'] = error_code(exc)
    if 'ports' not in result['errors']:
        for service in ('server', 'http', 'https', 'rtmp', 'rtsp', 'onvif'):
            port = bc._ports.get(service, {})
            if 'enable' in port:
                values[f'port_{service}'] = port['enable']
            if 'port' in port:
                values[f'port_{service}_number'] = port['port']
    storage = next(iter(overview.get('storage', [])), None)
    if storage is not None:
        values['sd_mounted'] = storage['mounted']
        if storage['formatted'] in (0, 1):
            values['sd_formatted'] = bool(storage['formatted'])
        for field in ('capacity', 'free'):
            if storage.get(field) is not None:
                values['sd_' + field] = round(storage[field] / 1000, 1)
    enc = client._enc_settings.get(0, {})
    for profile in ('main', 'sub'):
        stream = enc.get(profile + 'Stream', {})
        width, height = stream.get('width'), stream.get('height')
        if width and height:
            values[profile + '_size'] = f'{width} × {height}'
        for field, source in [('codec', 'vType'), ('fps', 'frameRate'), ('kbps', 'bitRate')]:
            if stream.get(source) is not None:
                values[f'{profile}_{field}'] = stream[source]
    if (audio := enc.get('mainStream', {}).get('audio')) in (0, 1):
        values['audio'] = bool(audio)
    if spec.battery and 'battery' not in overview['errors']:
        try:
            if (temp := client.battery_temperature(0)) is not None:
                values['battery_temp'] = temp
            if client.battery_percentage(0) is not None:
                values['battery_state'] = client.battery_status(0)
            result['uninterpreted']['battery'] = battery_diagnostics(client._battery.get(0, {}))
        except (KeyError, ValueError) as exc:
            result['errors']['battery_details'] = error_code(exc)

    async def read(label, query, value):
        try:
            async with asyncio.timeout(6):
                await query()
            observed = value()
            if observed is None:
                raise ValueError('missing value')
            values[label] = observed
        except Exception as exc:
            result['errors'][label] = error_code(exc)

    async def read_xml(label, command, project=None, channel=0, extra_fields=(), body='', extension='',
                       group='', parse=None, retry=3):
        try:
            async with asyncio.timeout(4):
                root = ET.fromstring(await bc.send(
                    cmd_id=command, channel=channel, body=body, extension=extension, retry=retry))
            if project is not None:
                values.update(project(root))
            if extra_fields:
                extra = pick_settings(root, ((name, path, str) for name, path in extra_fields))
                result['uninterpreted'].setdefault(label, {}).update(extra)
            if parse is not None and (extra := parse(root)):
                result['uninterpreted'].setdefault(group, {}).update(extra)
            return root
        except Exception as exc:
            result['errors'][label] = error_code(exc)

    await read_xml('device', 80, lambda root: pick_settings(root, (
        ('build', './/buildDay', str), ('configuration_version', './/cfgVersion', str),
        ('device_detail', './/detail', str),
    )), channel=None, extra_fields=tuple((name, f'.//{name}') for name in (
        'IEClient', 'helpVersion', 'pakSuffix', 'cc3200Version', 'spVersion', 'aiVersion')))
    await read_xml('uid', 114, lambda root: pick_settings(root, (('uid', './/uid', str),)), channel=None)
    if not spec.battery:
        await read_xml('firmware_status', 197, lambda root: pick_settings(root, (
            ('latest_status', './/OnlineNewFirmwareInfo/hasNewFirmware', read_switch),
        )), channel=None)
    await read_xml('smart_link', 393, smart_link_settings, channel=None)
    await read_xml('abilities', 199, channel=None, extra_fields=tuple((name, f'.//{name}') for name in (
        'autoUpdate', 'audioTalk', 'timelapse', 'IOTLink', 'reportNetinfo', 'networkDiagnosis',
        'encryptRecord', 'newIspCfg', 'ledCtrl', 'aitype', 'recordCfg', 'sceneModeCfg', 'batteryMode',
        'rtsp', 'onvif', 'rtmp', 'audioAlarm', 'dynamicReso', 'ptzType', 'autoFocus', 'nasVersion', 'cloudVersion',
        'diskNum', 'IOInputPortNum', 'IOOutputPortNum', 'gps', 'IOTLinkActionMax', 'pushAlarm',
    )), parse=extra_settings.all_texts('smartHome.item.name', 'smartHome/item/name'), group='abilities')
    await read_xml('clock_settings', 104, lambda root: pick_settings(root, (
        ('date_format', './/SystemGeneral/osdFormat', str), ('time_format', './/SystemGeneral/timeFormat', int),
        ('login_lock', './/SystemGeneral/loginLock', read_switch),
    )), channel=None, extra_fields=tuple((name, f'.//SystemGeneral/{name}') for name in (
        'lockTime', 'allowedTimes', 'language', 'timeZone', 'deviceId')) + (('norm', './/Norm/norm'),))
    await read_xml('wifi', 116, lambda root: pick_settings(root, (
        ('wifi_ssid', './/Wifi/ssid', str), ('wifi_channel', './/Wifi/channel', int),
        ('wifi_band_policy', './/Wifi/freqPolicy', int),
    )), body=xmls.WifiSSID, extra_fields=tuple((name, f'.//Wifi/{name}') for name in ('type', 'mode', 'countryCode', 'isNVRSsid')))
    await read_xml('ntp', 38, lambda root: pick_settings(root, (
        ('ntp_enabled', './/Ntp/enable', read_switch), ('ntp_server', './/Ntp/server', str),
        ('ntp_port', './/Ntp/port', int), ('ntp_interval', './/Ntp/synchronizeInterval', int),
    )), channel=None)

    await read_xml('recording', 81, lambda root: project_schedule(root, 'Record', 'recording', 'schedule', detail=True))
    await read_xml('record_config', 54, lambda root: pick_settings(root, (
        ('post_seconds', './/RecordCfg/recordDelayTime', int),
        ('pre_seconds', './/RecordCfg/preRecordTime', int),
        ('segment_minutes', './/RecordCfg/packageTime', int),
        ('overwrite_mode', './/RecordCfg/cycle', int),
    )) | xml_list_value(root, 'post_seconds_choices', './/RecordCfg/timeList/time')
       | xml_list_value(root, 'overwrite_choices', './/RecordCfg/cyclelist/item'), extra_fields=(
        ('RecordCfg.recordAbility', './/RecordCfg/recordAbility'),
    ))
    await read_xml('timelapse', 319, lambda root: pick_settings(root, (
        ('timelapse_overwrite', './/timelapseCfg/overwrite', read_switch),
    )), extra_fields=(('timelapseCfg.maxFileNum', './/timelapseCfg/maxFileNum'),))
    await read_xml('encoding', 56, lambda root: pick_settings(root, tuple(
        (f'{profile}_gop', f'.//{profile}Stream/gop/cur', int) for profile in ('main', 'sub')
    )), extra_fields=tuple((f'{profile}Stream.gop.{field}', f'.//{profile}Stream/gop/{field}')
                           for profile in ('main', 'sub') for field in ('min', 'max'))
        + tuple((f'{profile}Stream.{field}', f'.//{profile}Stream/{field}')
                for profile in ('main', 'sub') for field in ('encoderType', 'encoderProfile'))
        + (('isNoTranslateFrame', './/isNoTranslateFrame'),))

    if spec.battery:
        await read('pir', lambda: bc.GetPirInfo(0), lambda: client.pir_enabled(0))
        if client.pir_enabled(0) is not None:
            result['values']['pir_sensitivity'] = client.pir_sensitivity(0)
        await read_xml('detection', 212, lambda root: pick_settings(root, (
            ('pir_reduce_false_alarm', './/rfAlarmCfg/reduceFalseAlarm', read_switch),
        )), extra_fields=tuple((name, f'.//rfAlarmCfg/{name}') for name in ('interval', 'maxAlarmTime')))
        await read_xml('power', 626, extra_fields=tuple((name, f'.//BatteryMode/{name}') for name in (
            'batteryMode', 'pirEnable', 'pirCdSec', 'recEnable', 'recordTimeSec', 'pirSensitive', 'autoLongrun',
        )))
        await read_xml('scene', 601, lambda root: pick_settings(root, (
            ('scene_mode', './/sceneModeCfg/enable', read_switch),
        )), channel=None, extra_fields=(('curSceneId', './/sceneModeCfg/curSceneId'),))
        await read_xml('ai_extend_record', 655, lambda root: pick_settings(root, (
            ('ai_extend_record', './/aiExtendRecord/enable', read_switch),
        )))
    else:
        await read('motion_sensitivity', lambda: bc.GetMdAlarm(0), lambda: client.md_sensitivity(0))
        await read_xml('motion_schedule', 46, lambda root: xml_motion_schedule(root), group='detection', parse=extra_settings.motion_area)
        await read_xml('day_night_threshold', 296, lambda root: pick_settings(root, (
            ('day_night_state', './/DayNightThreshold/stat', str),
            ('day_night_threshold', './/DayNightThreshold/thresholdval/cur', int),
            ('day_night_threshold_min', './/DayNightThreshold/thresholdval/min', int),
            ('day_night_threshold_max', './/DayNightThreshold/thresholdval/max', int),
        )), group='image', parse=extra_settings.fields('DayNightThreshold/threshold'))
    for kind in ('people', 'vehicle', 'dog_cat'):
        await read_xml(kind, 342, lambda root: pick_settings(root, (
            (kind, './/AiDetectCfg/sensitivity', int), (kind + '_delay', './/AiDetectCfg/stayTime', int),
            *((kind + '_' + field, f'.//AiDetectCfg/{field}', int) for field in (
                'minTargetWidth', 'minTargetHeight', 'maxTargetWidth', 'maxTargetHeight',
            )),
        )), body=xmls.GetAiAlarm.format(channel=0, ai_type=kind), group='detection', parse=extra_settings.ai_detection(kind))
    for kind in ('other', 'face'):
        await read_xml(kind, 342, body=xmls.GetAiAlarm.format(channel=0, ai_type=kind), group='detection',
                       parse=extra_settings.ai_detection(kind, settings=True))
    if spec.battery:
        await read_xml('motion_area', 46, group='detection', parse=extra_settings.motion_area)
    await read_xml('detection', 299, extra_fields=tuple((name, f'.//AiCfg/{name}') for name in (
        'smartTrack', 'smartTrackMode', 'smartTrackModeAbility', 'smartTrackType',
        'smartTrackPt', 'smartTrackObjectStopDelay', 'smartTrackObjectDisappearDelay', 'detectType',
    )))
    await read('light_mode', lambda: bc.get_floodlight(0), lambda: client.whiteled_mode(0))
    light = client.whiteled_settings(0) or {}
    for field, source in [('light_brightness', 'bright'), ('light_seconds', 'event_on_time')]:
        if (value := light.get(source)) is not None:
            values[field] = value
    await read_xml('light', 289, lambda root: pick_settings(root, (
        ('light_detect_types', './/FloodlightTask/detectType', detection_names),
        ('light_brightness_min', './/FloodlightTask/brightness_min', int),
        ('light_brightness_max', './/FloodlightTask/brightness_max', int),
    )) | xml_light_schedule(root), extra_fields=tuple((path.replace('/', '.'), f'.//FloodlightTask/{path}') for path in (
        'preview_auto', 'lightSensThreshold/min', 'lightSensThreshold/max', 'lightSensThreshold/lightCur',
        'lightSensThreshold/darkCur', 'lightSensThreshold/lightDef', 'lightSensThreshold/darkDef',
        'FloodlightScheduleList/maxNum', 'nightLongViewMultiBrightness/enable',
        *(f'nightLongViewMultiBrightness/{part}/{field}' for part in ('alarmBrightness', 'alarmDelay')
          for field in ('cur', 'def', 'min', 'max')),
    )), group='light', parse=extra_settings.fields(('schedule.startHour / startMin / endHour / endMin', *(
        f'FloodlightTask/schedule/{part}' for part in ('startHour', 'startMin', 'endHour', 'endMin')))))
    await read_xml('network', 76, lambda root: pick_settings(root, (
        ('net_mask', './/Ip/mask', str), ('net_gateway', './/Ip/gateway', str),
        ('net_mac', './/Ip/mac', str), ('net_dns1', './/Dns/dns1', str), ('net_dns2', './/Dns/dns2', str),
        ('net_dhcp', './/Dhcp/enable', read_switch),
    )), channel=0 if spec.battery else None)
    await read_xml('osd', 44, lambda root: pick_settings(root, (
        ('osd_name', './/OsdChannelName/enable', read_switch),
        ('osd_time', './/OsdDatetime/enable', read_switch),
        ('osd_watermark', './/enWatermark', read_switch), ('motion_mark', './/motionMark', read_switch),
    )) | osd_positions(root), extra_fields=tuple((f'{section}.{field}', f'.//{section}/{field}')
                            for section in ('OsdChannelName', 'OsdDatetime')
                            for field in ('topLeftX', 'topLeftY', 'width', 'height', 'enBgcolor')))
    picture = await read_xml('image', 26, lambda root: pick_settings(root, (
        ('image_flip', './/flip', read_switch), ('image_mirror', './/mirror', read_switch),
        ('image_day_night', './/DayNight/mode', str), ('image_flicker', './/PowerLineFrequency/mode', str),
        ('image_flicker_enabled', './/PowerLineFrequency/enable', read_switch),
        ('image_brightness', './/VideoInput/bright', int), ('image_contrast', './/VideoInput/contrast', int),
        ('image_saturation', './/VideoInput/saturation', int), ('image_sharpness', './/VideoInput/sharpen', int),
        ('image_exposure', './/Exposure/mode', str), ('image_tint', './/VideoInput/hue', int),
        ('image_white_balance', './/Scene/mode', str), ('image_red_gain', './/Scene/Redgain/cur', int),
        ('image_blue_gain', './/Scene/Bluegain/cur', int), ('image_backlight', './/BLC/enable', read_switch),
        ('image_backlight_value', './/BLC/backlight/cur', int), ('image_dynamic_range', './/BLC/dynamicrange/cur', int),
        ('image_noise_reduction', './/nr3d/enable', read_switch), ('image_noise_strength', './/nr3d/value', str),
    )), extra_fields=tuple((path.replace('/', '.'), f'.//{path}') for path in (
        'Exposure/Gainctl/curMin', 'Exposure/Gainctl/curMax', 'Exposure/Shutterctl/curMin',
        'Exposure/Shutterctl/curMax', 'Exposure/gainLevel', 'Exposure/shutterLevel', 'Scene/modeList',
        'BLC/mode', 'DayNight/Threshold', 'DayNight/IrcutMode', 'constantFrameRate', 'firstFrameStrategy',
        *(f'{mode}/{field}' for mode in ('bdDayColor', 'bdNight', 'bdNightColor')
          for field in ('mode', 'bright/cur', 'dark/cur')),
    )))
    await read_xml('privacy_mask', 52, lambda root: pick_settings(root, (
        ('privacy_mask', './/Shelter/enable', read_switch),
    )) | privacy_mask_regions(root))
    await read('audio_volume', lambda: bc.GetAudioCfg(0), lambda: client._audio_settings.get(0, {}).get('volume'))
    await read_xml('audio_noise', 439, lambda root: pick_settings(root, (
        ('audio_noise_enabled', './/aiDenoise/enable', read_switch), ('audio_noise_level', './/aiDenoise/level', int),
    )))
    await read('status_led', lambda: bc.get_status_led(0), lambda: client._status_led_settings.get(0, {}).get('state'))
    if state := client._ir_settings.get(0, {}).get('state'):
        values['ir_mode'] = state
    await read_xml('siren', 232, lambda root: project_schedule(root, 'AudioTask', 'siren', 'siren_schedule', detail=True))
    for label, command, section in (('email', 217, 'EmailTask'), ('ftp', 70, 'FtpTask'), ('push', 219, 'PushTask')):
        await read_xml(label, command, lambda root: project_schedule(root, section, label, label + '_schedule', detail=True))
    await read_xml('push_config', 363, lambda root: pick_settings(root, (
        ('push_interval', './/PushCfg/interval', int), ('push_rich', './/PushCfg/richNotificationEnable', read_switch),
    )), channel=None, extra_fields=(('PushCfg.consentAgreement', './/PushCfg/consentAgreement'),))
    await read_xml('mail_config', 42, email_settings, channel=None,
                   extra_fields=tuple((f'Email.{field}', f'.//Email/{field}') for field in (
                       'emailAuthTypeList', 'emailLoginType', 'anonymous', 'attachmentType', 'textType', 'emailAttachType',
                   )))
    await read_xml('ftp_config', 68, ftp_settings, channel=None,
                   extra_fields=tuple((f'Ftp.{field}', f'.//Ftp/{field}') for field in (
                       'mode', 'autoDir', 'picPolicy', 'videoPolicy', 'streamType', 'ftpVersion', 'intervals',
                       'picIntervals', 'picWidth', 'picHeight', 'fileLen', 'bnameEncrypt', 'delay', 'picType',
                   )))
    await read_xml('users', 58, user_settings, channel=None, extension=xmls.UserList.format(username=bc._username))
    await read_xml('online_users', 120, extra_settings.online_users, channel=None)
    all_permissions = xmls.AbilityInfo.replace(
        'image, video', 'system, network, alarm, record, video, image').format(username=bc._username)
    with suppress(TimeoutError):  # Never let a camera that ignores these commands delay the other values for long.
        async with asyncio.timeout(25):
            for group, command, channel, parse in extra_settings.EXTRA_READS:
                await read_xml(f'{group}_{command}', command, channel=channel, group=group, parse=parse, retry=1,
                               extension=all_permissions if command == 151 else '')
            if picture is not None:
                await read_xml('image_default', 132, group='image',
                               parse=lambda root: extra_settings.image_changes(picture, root))
    if spec.battery and not valid_battery_signal(values.get('signal')):
        values.pop('signal', None)
        # NetInfo can arrive after login. The host-level query also works once Wi-Fi is ready.
        for attempt in range(3):
            signal = client.wifi_signal(None)
            if valid_battery_signal(signal):
                break
            if attempt < 2:
                await asyncio.sleep(2)
                with suppress(ReolinkError, TimeoutError):
                    async with asyncio.timeout(2):
                        await bc.get_wifi_signal()
        if valid_battery_signal(signal):
            values['signal'] = signal
            result['errors'].pop('signal', None)
    result['assessment'] = assess_settings(result['uninterpreted'], values)
    return result


# Bits of the ability numbers, as decoded by reolink_aio. Other bits are left alone. The preview light and the push bits
# come from comparing the two tested models with the pages that the official app shows for each of them.
ABILITY_BITS = {
    'aitype': {1: 'people', 2: 'vehicle', 3: 'face', 4: 'dog_cat', 6: 'other', 7: 'tracking', 8: 'delay',
               9: 'sensitivity', 17: 'package', 22: 'tracking', 25: 'tamper'},
    'ledCtrl': {0: 'status_led', 3: 'preview_light', 5: 'light_timer', 12: 'ir_brightness', 17: 'color_temperature', 19: 'event_light'},
    'newIspCfg': {0: 'day_night', 1: 'anti_flicker', 2: 'exposure', 8: 'brightness', 9: 'contrast',
                  10: 'saturation', 11: 'hue', 12: 'sharpness', 14: 'shadows'},
    'recordCfg': {7: 'pre_record', 8: 'ai_extend'},
    'pushAlarm': {2: 'push_interval', 5: 'push_picture'},
}


def assess_settings(raw, values=None):
    """Decode ability numbers, and find values that do not describe this camera.

    Firmware answers with a common template for functions that the camera lacks. Some replies
    also hold meaningless numbers. Both look like settings unless they are marked.
    """
    def number(group, name):
        try:
            return int(raw.get(group, {}).get(name, ''))
        except (TypeError, ValueError):
            return None

    abilities = {}
    for name, bits in ABILITY_BITS.items():
        value = number('abilities', name)
        if value is not None and value >= 0:
            abilities[name] = list(dict.fromkeys(feature for bit, feature in bits.items() if value >> bit & 1))
    if 'ledCtrl' in abilities and number('abilities', 'ledCtrl') & 6 == 6:
        abilities['ledCtrl'].append('spotlight')

    def rows(group, prefix=''):
        return [f'{group}/{name}' for name in raw.get(group, {}) if name.startswith(prefix)]

    template = []
    if picture := abilities.get('newIspCfg'):  # Older firmware reports 0 and lists its functions elsewhere.
        if 'exposure' not in picture:
            template += rows('image', 'Exposure.') + ['image_exposure']
        if 'hue' not in picture:
            template.append('image_tint')
        if 'shadows' not in picture:
            template += rows('image', 'bd')
    if number('detection', 'smartTrackModeAbility') == 0:
        template += rows('detection', 'smartTrack')
    if number('abilities', 'ptzType') == 0:
        template += rows('ptz')
    for kind in ('face', 'other'):
        if 'aitype' in abilities and kind not in abilities['aitype']:
            template += rows('detection', f'AiDetectCfg[{kind}]')
    if raw.get('wifi', {}).get('mode') == 'station' and raw.get('remote', {}).get('LinkType.type') == 'PPPOE':
        template.append('remote/LinkType.type')
    if 'spotlight' not in abilities.get('ledCtrl', ['spotlight']):
        template += rows('light') + ['light_mode', 'light_brightness', 'light_brightness_min', 'light_brightness_max',
                                     'light_seconds', 'light_detect_types', 'light_schedule']
    if lights := abilities.get('ledCtrl'):
        if 'status_led' not in lights:
            template.append('status_led')
        if 'preview_light' not in lights:
            template += rows('light', 'preview_auto')
        if 'light_timer' not in lights:
            template += rows('light', 'schedule.')
    if push := abilities.get('pushAlarm'):
        template += [field for field, ability in (('push_interval', 'push_interval'), ('push_rich', 'push_picture'))
                     if ability not in push]
    template += rows('detection', 'AiDetectCfg[other].area')  # Non-detection zones do not apply to other motion.
    invalid = []
    if any(number('power', name) not in (None, 0, 1) for name in ('pirEnable', 'recEnable')):
        invalid += rows('power')
    if (number('detection', 'maxAlarmTime') or 0) < 0:
        invalid.append('detection/maxAlarmTime')
    values = values or {}
    # Band code 2 is confirmed as 5 GHz for the tested models only. These channels do not exist at 5 GHz.
    if (values.get('model') in SUPPORTED_MODELS and number('wifi', 'type') == 2
            and values.get('wifi_channel', 36) <= 14):
        invalid.append('wifi_channel')
    return {'abilities': abilities, 'template': list(dict.fromkeys(template)), 'invalid': invalid}


def battery_diagnostics(battery):
    # The library renames lowPower but preserves the other selected device values.
    fields = ('voltage', 'current', 'adapterStatus', 'batteryVersion', 'lowPower', 'powerSupplyStatus')
    result = {}
    for name in fields:
        value = battery.get('lowPowerFlag' if name == 'lowPower' else name)
        if isinstance(value, (str, int)) and value != '':
            result[name] = value
    return result


def read_switch(value):
    if value not in ('0', '1', 'open', 'close', 'on', 'off', 'true', 'false'):
        raise ValueError('unrecognized switch')
    return value in ('1', 'open', 'on', 'true')


def valid_battery_signal(value):
    return isinstance(value, int) and -127 <= value < 0 and value != -10


def xml_list_value(root, key, path):
    values = [item.text.strip() for item in root.findall(path)
              if item.text and re.fullmatch(r'-?\d{1,6}', item.text.strip())]
    return {key: '、'.join(values)} if values else {}


def clock_span(root, start, end):
    parts = pick_settings(root, tuple((field, field, int) for field in (start + 'Hour', start + 'Min', end + 'Hour', end + 'Min')))
    if len(parts) == 4:
        return f'{parts[start + "Hour"]:02}:{parts[start + "Min"]:02}〜{parts[end + "Hour"]:02}:{parts[end + "Min"]:02}'
    return None


def xml_light_schedule(root):
    schedule = root.find('.//lightAlarmSchedule')
    span = clock_span(schedule, 'start', 'end') if schedule is not None else None
    return {'light_schedule': span} if span else {}


def xml_motion_schedule(root):
    intervals = []
    for row in root.findall('.//sensitivityInfoList/sensitivityInfo'):
        fields = pick_settings(row, tuple((field, field, int) for field in (
            'beginHour', 'beginMinute', 'endHour', 'endMinute', 'sensitivity',
        )))
        if len(fields) == 5:
            intervals.append(f'{fields["beginHour"]:02}:{fields["beginMinute"]:02}〜'
                             f'{fields["endHour"]:02}:{fields["endMinute"]:02}　感度 {fields["sensitivity"]}')
    return {'motion_schedule': ' / '.join(intervals)} if intervals else {}


def detection_names(value):
    names = {'people': '人物', 'vehicle': '車両', 'dog_cat': '動物', 'MD': '任意の動き', 'other': 'その他の動き'}
    return '、'.join(names.get(kind, kind) for kind in map(str.strip, value.split(',')) if kind)


def email_settings(root):
    email = root.find('.//Email')
    if email is None:
        return {}
    recipients = sum(bool(email.findtext(f'address{i}', '').strip()) for i in (1, 2, 3))
    return {'email_recipient_count': recipients} | pick_settings(email, (
        ('email_host', 'smtpServer', str), ('email_port', 'smtpPort', int), ('email_ssl', 'ssl', read_switch),
        ('email_interval', 'interval', int), ('email_auth', 'emailAuthType', str), ('email_auth_status', 'emailAuthStatus', str),
    ))


def ftp_settings(root):
    ftp = root.find('.//Ftp')
    if ftp is None:
        return {}
    return {'ftp_server_configured': bool(ftp.findtext('server', '').strip())} | pick_settings(ftp, (
        ('ftp_host', 'server', str), ('ftp_port', 'port', int), ('ftp_anonymous', 'nonymous', read_switch),
        ('ftp_require_tls', 'onlyFtps', read_switch), ('ftp_remote_dir', 'remoteDir', str),
    ))


def user_settings(root):
    listing = root.find('.//UserList')
    if listing is None:
        return {}
    users = []
    for row in listing.findall('User'):
        name, level = row.findtext('userName'), row.findtext('userLevel')
        if name:
            role = {'1': '管理者', '2': 'ユーザー'}.get(level, f'種別 {level}' if level else '種別未取得')
            users.append(f'{name}（{role}）')
    return {'users': '\n'.join(users)} if users else {}


def smart_link_settings(root):
    listing = root.find('.//IOTBindInfoList')
    if listing is None:
        return {}
    items = listing.findall('item')
    if len(listing) and not items:
        return {}
    return xml_list_value(root, 'smart_link_modes', './/IOTBindInfoList/item/mode') | {'smart_link': len(items)}


# 65536 is the right or bottom edge and 65537 is the center. Firmware uses 0 or 1 for the left or top edge.
OSD_POSITIONS = {(x, y): label for start in '01' for (x, y), label in {
    (start, start): '左上', ('65537', start): '上中央', ('65536', start): '右上',
    (start, '65536'): '左下', ('65537', '65536'): '下中央', ('65536', '65536'): '右下',
}.items()}


def osd_positions(root):
    result = {}
    for key, section in (('osd_name_position', 'OsdChannelName'), ('osd_time_position', 'OsdDatetime')):
        x = root.findtext(f'.//{section}/topLeftX')
        y = root.findtext(f'.//{section}/topLeftY')
        label = OSD_POSITIONS.get((x, y))
        if label:
            result[key] = label
        elif x is not None and y is not None:
            result[key] = f'位置コード {x}, {y}'
    return result


def privacy_mask_regions(root):
    mask = root.find('Shelter')
    if mask is None:
        return {}
    return {'privacy_regions': len(mask.findall('./shelterList/Shelter'))}


def pick_settings(root, fields):
    result = {}
    for field, path, convert in fields:
        if text := root.findtext(path):
            with suppress(ValueError):
                result[field] = convert(text.strip())
    return result


def project_schedule(root, element, enabled_key, schedule_key, detail=False):
    result = pick_settings(root, ((enabled_key, f'.//{element}/enable', read_switch),))
    schedules = {}
    tables = {}
    for row in root.findall(f'.//{element}/typeScheduleList/item'):
        kind, table = row.findtext('type'), row.findtext('valueTable', '').strip()
        if kind in ('MD', 'Normal', 'people', 'vehicle', 'dog_cat', 'other') and len(table) == 168 and set(table) <= {'0', '1'}:
            schedules[kind] = table.count('1')
            if detail:
                tables[kind] = table
    if schedules:
        result[schedule_key] = schedules
    if tables:
        result[schedule_key + '_hours'] = tables
    return result


def wifi_scan_result(response, ssid):
    root = ET.fromstring(response)
    if root.find('.//Wifi') is None:
        raise ValueError('missing Wi-Fi scan response')
    samples = []
    for network in root.findall('.//udidList/udid'):
        if network.findtext('name') != ssid:
            continue
        try:
            signal = int(network.findtext('signal') or '')
        except ValueError:
            continue
        if -127 <= signal < 0:
            samples.append(signal)
    return {'ssid': ssid, 'count': len(samples), 'min_dbm': min(samples, default=None),
            'max_dbm': max(samples, default=None), 'checked_at': datetime.now().astimezone().isoformat(timespec='seconds')}


async def scan_battery_wifi(client):
    body = xmls.WifiSSID.replace('<scanAp>0</scanAp>', '<scanAp>1</scanAp>')
    async with asyncio.timeout(15):
        response = await client.baichuan.send(cmd_id=116, channel=0, body=body)
    target = BATTERY_WIFI_SSID if isinstance(BATTERY_WIFI_SSID, str) else ''
    target = target or ET.fromstring(response).findtext('.//Wifi/ssid', '')
    result = wifi_scan_result(response, target)
    signal = client.wifi_signal(None)
    if not valid_battery_signal(signal):
        with suppress(ReolinkError, TimeoutError):
            async with asyncio.timeout(3):
                await client.baichuan.get_wifi_signal()
        signal = client.wifi_signal(None)
    result['connected_dbm'] = signal if valid_battery_signal(signal) else None
    return result


class ClipUnavailable(Exception):
    pass


class ClipNotIndexed(ClipUnavailable):
    pass


class ClipUnclear(ClipUnavailable):
    pass


def recording_range(key, start, end, day=None, saving=False):
    """Only request a clip still in the local SD index. Never use a filename as a path."""
    if key not in CAMERAS or not start or not end or end <= start:
        raise ClipNotIndexed
    name = 'recordings.json' if day is None else f'recordings-{day.isoformat()}.json'
    if saving:
        # The viewer's own copy of the rows that it is saving. An update can drop old rows from the other files meanwhile.
        name = 'recordings-saving.json'
    path = ROOT / 'output' / key / name
    try:
        index = json.loads(path.read_bytes())
    except FileNotFoundError:
        raise ClipNotIndexed from None
    for row in index['clips']:
        if (start, end) == tuple(camera_time(datetime.fromisoformat(row[k])) for k in ('start', 'end')):
            return start, end
    raise ClipNotIndexed


@asynccontextmanager
async def mp4_writer(path, seconds=None):
    """Takes MPEG-TS and writes a seekable MP4 without transcoding. With seconds, the MP4 ends there."""
    limit = [] if seconds is None else ['-t', str(seconds)]
    process = await asyncio.create_subprocess_exec(
        video_tool('ffmpeg'), '-nostdin', '-n', '-v', 'error', '-protocol_whitelist', 'pipe',
        '-f', 'mpegts', '-i', 'pipe:0', '-map', '0:v:0', '-map', '0:a:0?',
        '-c', 'copy', '-bsf:a', 'aac_adtstoasc', *limit, '-f', 'mp4', str(path),
        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        yield process.stdin
        process.stdin.close()
        if await process.wait() != 0 or not path.stat().st_size:
            raise ClipUnavailable
    except (ConnectionError, ClipUnavailable):
        with suppress(TimeoutError):  # The pipe breaks a moment before FFmpeg ends.
            if await asyncio.wait_for(process.wait(), 1) == FFMPEG_DRIVE_FULL:
                raise OSError(errno.ENOSPC, os.strerror(errno.ENOSPC)) from None
        raise
    finally:
        if process.returncode is None:
            with suppress(ProcessLookupError):
                process.kill()
            await process.wait()


async def fetch_clip(client, start, end, profile, path):
    # Use the same Baichuan media demuxer as stream_mp4. Write the MP4 directly
    # to the local file, without holding a full clip in RAM.
    media = MediaStream()
    seconds = int((end - start).total_seconds())
    async with mp4_writer(path, seconds) as mp4:
        chunks = client.baichuan._download_recording(0, start, end, profile, media)
        update = 0
        async with aclosing(chunks), aclosing(media._decode_mpegts(chunks)) as packets:
            async for packet in packets:
                if packet:
                    mp4.write(packet)
                    await mp4.drain()
                if monotonic() >= update:
                    print(min(99, int(100 * media.video_duration / seconds)), flush=True)
                    update = monotonic() + 0.35
                if media.video_duration >= seconds:
                    break
    if media.video_duration + min(3, seconds * 0.25) < seconds:
        raise ClipUnavailable


# To copy this class, also take ClipUnavailable, ClipUnclear and the imports that it uses. save_clip shows how to feed it,
# with data from an internal method of reolink_aio. It was tried with version 0.23.4 only.
# Reading the data in feed is adapted from that library, so keep THIRD_PARTY_NOTICES.md with a copy.
class RecordingPicker:
    """Takes one whole recording out of a media stream that can also hold parts of its neighbours.

    The times in the list have no fractions of a second, so a request for exactly that range can miss the last
    frames. Asking for END_MARGIN more brings them, and with them the start of the next recording and the end of
    an earlier one that overlaps. Each recording arrives as its own run of frames: between two runs, the clock of
    the frames goes back or jumps ahead.

    Measured with two models: a recording was 0 to 2 seconds longer than in the list, never shorter. A next recording
    went on to the end of the request. So if no border shows between the two, the run is END_MARGIN too long.
    """
    END_MARGIN = 4  # seconds
    LONGER = 2.5  # seconds that a recording can be longer than in the list
    GAP = 500_000  # microseconds between two frames of the same recording, at most. Half of it before a key frame.

    def __init__(self, start, seconds, file):
        # The camera stamps its key frames with the local time, as if that were UTC.
        self._second = int(start.replace(tzinfo=timezone.utc).timestamp())
        self._name = bytes((start.year - 1900, start.month, start.day, start.hour, start.minute, start.second))
        self._other_first = False
        self._seconds = seconds
        self._file = file
        self._runs = []  # [position in the file, length in microseconds] of each run that starts in the wanted second
        self._wanted = False
        self._damaged = set()  # Runs with a part missing.
        self._stamped = True
        self._clock = None
        self._rest = b''

    @property
    def progress(self):
        return self._runs[-1][1] / 1e6 / self._seconds if self._runs else 0

    def feed(self, chunk):
        data = self._rest + chunk
        at = 0
        while len(data) - at >= 8:
            magic = data[at:at + 4]
            if magic in MAGIC_STREAM_HEADER:
                size = 32
            elif magic in MAGIC_VIDEO:
                if len(data) - at < 28:
                    break
                length, extra, clock, stamp = struct.unpack_from('<IIIxxxxI', data, at + 8)
                size = 24 + extra + length + -length % 8
            elif magic in MAGIC_AUDIO:
                length, = struct.unpack_from('<H', data, at + 4)
                size = 8 + length + -length % 8
            else:
                # Like the library: go on with the next known mark. One can be split over two chunks.
                if self._wanted:
                    self._damaged.add(len(self._runs) - 1)
                at = min((found for mark in MAGICS if (found := data.find(mark, at + 1)) >= 0), default=len(data) - 3)
                continue
            if len(data) - at < size:
                break
            if magic in MAGIC_STREAM_HEADER and not self._runs:
                # Holds the start of the recording that comes first. That can be an earlier one that ends just before.
                self._other_first = any(data[at + 18:at + 24]) and data[at + 18:at + 24] != self._name
            if magic in MAGIC_VIDEO:
                self._frame(magic == MAGIC_VIDEO[0], stamp if extra >= 4 else None, clock)
            if self._wanted and magic not in MAGIC_STREAM_HEADER:
                self._file.write(data[at:at + size])
            at += size
        self._rest = data[at:]

    def _frame(self, key_frame, stamp, clock):
        gap = None if self._clock is None else (clock - self._clock) & 0xFFFFFFFF  # The clock starts again after 71 minutes.
        self._clock = clock
        if key_frame and stamp is None:
            self._stamped = False
        # Every recording starts with a key frame, so a smaller gap is enough there.
        if gap is None or gap > (self.GAP // 2 if key_frame else self.GAP):
            self._wanted = key_frame and stamp == self._second and not (gap is None and self._other_first)
            if self._wanted:
                self._runs.append([self._file.tell(), 0])
        elif self._wanted:
            self._runs[-1][1] += gap

    def find(self):
        """The part of the file that holds the recording, after the camera has reported the end of the data.
        An earlier recording can end in the wanted second as well, so the length has to fit too."""
        if not self._stamped:
            raise ClipUnclear  # Nothing shows which recording this is.
        if self._wanted and self._rest:
            self._damaged.add(len(self._runs) - 1)  # The last frame or piece of sound is cut off.
        ends = [begin for begin, _ in self._runs[1:]] + [self._file.tell()]
        # The last frame starts a moment before the end.
        long_enough = [(number, begin, end, length / 1e6) for number, ((begin, length), end) in enumerate(zip(self._runs, ends))
                       if length / 1e6 >= self._seconds - 0.2]
        if not long_enough:
            raise ClipUnavailable
        if len(long_enough) != 1 or long_enough[0][3] > self._seconds + self.LONGER:
            raise ClipUnclear
        number, begin, end, _ = long_enough[0]
        if number in self._damaged:
            raise ClipUnavailable
        return begin, end


async def save_clip(client, start, end, path):
    """Write the whole recording, in the quality that the camera recorded, as an MP4."""
    seconds = int((end - start).total_seconds())
    # Windows removes this file when it is closed, even if this program is stopped.
    with TemporaryFile(dir=path.parent) as file:
        picker = RecordingPicker(start, seconds, file)
        chunks = client.baichuan._download_recording(
            0, start, end + timedelta(seconds=picker.END_MARGIN), 'main', MediaStream())
        update = 0
        async with aclosing(chunks):
            async for chunk in chunks:
                picker.feed(chunk)
                if monotonic() >= update:
                    print(min(99, int(100 * picker.progress)), flush=True)
                    update = monotonic() + 0.35
        begin, stop = picker.find()

        async def recording():
            file.seek(begin)
            while part := file.read(min(1 << 18, stop - file.tell())):
                yield part

        async with mp4_writer(path) as mp4, aclosing(MediaStream()._decode_mpegts(recording())) as packets:
            async for packet in packets:
                if packet:
                    mp4.write(packet)
                    await mp4.drain()


def cancel_when_closed():
    """Cancel the current task when the viewer closes standard input, so the camera is still logged out."""
    task = asyncio.current_task()
    loop = asyncio.get_running_loop()

    def on_close():
        with suppress(OSError, RuntimeError):
            os.read(0, 1)
            loop.call_soon_threadsafe(task.cancel)

    threading.Thread(target=on_close, daemon=True).start()


async def playback(args):
    if not args.camera or not re.fullmatch('[a-f0-9]{32}', args.ticket or ''):
        raise ClipUnavailable
    start, end = recording_range(args.camera, args.start, args.end, args.date, args.saving)
    directory = LOCAL / 'playback'
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / (args.ticket + '.mp4')
    if path.exists():
        raise FileExistsError
    if args.watch:
        cancel_when_closed()
    try:
        async with camera(args.camera) as (client, _), asyncio.timeout(180):
            if args.saving:
                await save_clip(client, start, end, path)
            else:
                await fetch_clip(client, start, end, args.profile, path)
        print(100, flush=True)
    except BaseException:
        path.unlink(missing_ok=True)
        raise


async def inspect_camera(key):
    folder = ROOT / 'output' / key
    async with camera(key) as (client, info):
        result = await describe(client, info, CAMERAS[key])
        for label, func in [('snapshot', snapshot), ('recordings', recordings)]:
            try:
                async with asyncio.timeout(40):
                    result[label] = await func(client, folder)
            except Exception as e:
                result['errors'][label] = explain(e)
    save_local(folder / 'summary.json', json.dumps(result, indent=2).encode())
    return result


async def still_only(key):
    """Update only the still picture. A wired camera's card uses this.

    A battery camera's card updates everything at once instead, because waking it again later costs time and battery.
    """
    result = {'errors': {}}
    async with camera(key) as (client, _):
        try:
            async with asyncio.timeout(40):
                result['snapshot'] = await snapshot(client, ROOT / 'output' / key)
        except Exception as e:
            result['errors']['snapshot'] = explain(e)
    return result


VIDEO_FORMATS = {'H264': 'h264', 'H265': 'hevc'}
SOUND_RATE = 16000  # samples per second that the viewer gets
SOUND_WAITING = 32  # frames of 64 ms that may wait for the decoder of the sound


class LiveMedia(MediaStream):
    """The library's decoder, for a stream that goes on for hours instead of a recording.

    It drops sound while it knows no earlier picture. It also drops pictures whose time goes back by up to five minutes,
    which would happen here whenever the clock of the camera starts again from 0.
    """
    _overlap = property(lambda self: False, lambda self, value: None)

    def forget(self):
        """Drop what was passed on. An empty stand-in for the last picture stays, so that the next sound is kept."""
        seen = bool(self.video_frames)
        self.video_frames[:], self.frame_us[:] = ([b''], [0]) if seen else ([], [])
        for passed_on in (self.i_frame_indices, self._keyframe_times, self.audio_frames, self.audio_us):
            passed_on.clear()


async def live_video(client, profile, hear=None):
    """Read a single authenticated channel-0 Preview session. hear is called with each AAC frame of the sound, if given."""
    bc = client.baichuan
    code = {'main': 0, 'sub': 1}[profile]
    handle = code * 256
    xml = ('<?xml version="1.0" encoding="UTF-8"?>\n<body><Preview version="1.1">'
           f'<channelId>0</channelId><handle>{handle}</handle>'
           f'<streamType>{profile}Stream</streamType></Preview></body>')
    # Preview uses the low message byte for the stream number. reolink_aio
    # 0.23.4 exposes generic payloads but has no high-level live preview call.
    message = 0x100 + code
    queue_key = (3, message << 8)
    queue = asyncio.Queue()
    bc._payload_queue[queue_key] = queue
    media = LiveMedia()

    async def stop():
        with suppress(Exception):
            async with asyncio.timeout(3):
                await bc.send(cmd_id=4, body=xml, ch_id=0, mess_id=message, retry=1)

    try:
        await bc.send(cmd_id=3, body=xml, ch_id=0, mess_id=message, retry=1)
        while True:
            async with asyncio.timeout(6):
                chunk = await queue.get()
            if not chunk:
                break
            if queue.qsize() > 160 or media._pending_len > 8 * 1024 * 1024:
                raise BufferError
            media.decode_chunk(chunk, final=False)
            if hear is not None and media.audio_codec == 'aac':
                for frame in media.audio_frames:
                    hear(frame)
            for frame in media.video_frames:
                if frame:
                    yield media.video_codec, frame
            media.forget()
    finally:
        bc._payload_queue.pop(queue_key, None)
        await to_the_end(stop())


async def check_live(key, profile):
    frames = []
    target = 40 if profile == 'sub' else 80
    async with camera(key) as (client, _), asyncio.timeout(18):
        async with aclosing(live_video(client, profile)) as stream:
            async for codec, frame in stream:
                frames.append(frame)
                if len(frames) >= target:
                    break
    if len(frames) < target:
        raise EOFError
    result = await asyncio.to_thread(probe, b''.join(frames), VIDEO_FORMATS[codec])
    if int(result['nb_read_frames']) != target:
        raise ValueError
    return result


def picture_size(battery, profile):
    """The size of the pictures that view sends. Keep in step with FrameSize in CameraService.cs."""
    if profile == 'main':
        return '2560:1440'
    return '896:512' if battery else '640:360'


async def view(key, profile='sub', sound=None):
    """Pipe BGR frames to the Windows viewer, keeping the source aspect ratio. sound names its pipe for the sound."""
    # The viewer may close this while no picture comes. Do not wait for the next one, so there is time to log out.
    cancel_when_closed()
    size = picture_size(CAMERAS[key].battery, profile)
    ffmpeg = source = speaking = None
    heard = asyncio.Queue(SOUND_WAITING)

    def hear(frame):
        # The picture never waits for the sound. If the sound is not taken in time, a part of it is left out.
        with suppress(asyncio.QueueFull):
            heard.put_nowait(frame)

    async with camera(key) as (client, _):
        try:
            if sound is not None:
                speaking = asyncio.create_task(send_sound(heard, sound))
            async with aclosing(live_video(client, profile, hear if sound is not None else None)) as stream:
                async for codec, frame in stream:
                    if ffmpeg is None:
                        source, ffmpeg = codec, await start_decoder(codec, size)
                    if codec != source:
                        raise ValueError
                    ffmpeg.stdin.write(frame)
                    async with asyncio.timeout(5):
                        await ffmpeg.stdin.drain()
            raise EOFError
        finally:
            await to_the_end(stop_view(ffmpeg, speaking))


async def stop_view(ffmpeg, speaking):
    """End the decoder of the picture and the task of the sound. A problem with one must not leave the other running."""
    endings = [stop_decoder(ffmpeg)]
    if speaking is not None:
        speaking.cancel()
        endings.append(asyncio.wait([speaking]))
    await asyncio.gather(*endings, return_exceptions=True)


async def stop_decoder(ffmpeg):
    if ffmpeg is None:
        return
    ffmpeg.stdin.close()
    if ffmpeg.returncode is None:
        with suppress(ProcessLookupError):
            ffmpeg.kill()
    await ffmpeg.wait()


async def send_sound(heard, pipe):
    """Send the sound of a live view to the viewer. A failure ends only the sound."""
    ffmpeg = None
    try:
        frame = await heard.get()  # Some cameras or settings give no sound at all.
        ffmpeg = await start_sound_decoder(pipe)
        while True:
            ffmpeg.stdin.write(frame)
            await ffmpeg.stdin.drain()
            frame = await heard.get()
    except Exception as e:
        report('sound_' + type(e).__name__)
    finally:
        await to_the_end(stop_decoder(ffmpeg))


async def start_sound_decoder(pipe):
    """AAC to 16-bit PCM for the viewer's Speaker. Keep the rate in step with LiveSound.cs.

    With the probe size of the picture, FFmpeg would hold back the first three seconds.
    """
    return await asyncio.create_subprocess_exec(
        video_tool('ffmpeg'), '-nostdin', '-y', '-loglevel', 'error',
        '-protocol_whitelist', 'pipe', '-probesize', '32', '-analyzeduration', '0', '-fflags', 'nobuffer',
        '-f', 'aac', '-i', 'pipe:0', '-f', 's16le', '-ar', str(SOUND_RATE), '-ac', '1', '-flush_packets', '1',
        '\\\\.\\pipe\\' + pipe,
        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NO_WINDOW)


async def start_decoder(codec, size):
    scale = f'scale={size}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={size}:(ow-iw)/2:(oh-ih)/2'
    return await asyncio.create_subprocess_exec(
        video_tool('ffmpeg'), '-nostdin', '-loglevel', 'error',
        '-protocol_whitelist', 'pipe', '-f', VIDEO_FORMATS[codec], '-threads', '1',
        '-probesize', '32768', '-analyzeduration', '0', '-i', 'pipe:0',
        '-an', '-filter_threads', '1', '-vf', scale,
        '-fps_mode', 'passthrough', '-pix_fmt', 'bgr24', '-f', 'rawvideo', 'pipe:1',
        stdin=subprocess.PIPE, stdout=sys.stdout.buffer, stderr=subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NO_WINDOW)


async def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['info', 'refresh', 'snapshot', 'check', 'view', 'playback', 'history', 'calendar',
                                           'settings', 'wifi-scan'])
    parser.add_argument('--camera', choices=list(CAMERAS))
    parser.add_argument('--profile', choices=['main', 'sub'], default='sub')
    parser.add_argument('--start', type=datetime.fromisoformat)
    parser.add_argument('--end', type=datetime.fromisoformat)
    parser.add_argument('--ticket')
    parser.add_argument('--sound')
    parser.add_argument('--watch', action='store_true')
    parser.add_argument('--saving', action='store_true')
    parser.add_argument('--date', type=date.fromisoformat)
    parser.add_argument('--months', type=int, choices=range(1, 13), default=12)
    args = parser.parse_args()
    if args.action in ('calendar', 'settings', 'wifi-scan'):
        if not args.camera:
            parser.error('specify one camera')
        if args.action == 'calendar' and (args.date is None or args.date.day != 1 or args.date > datetime.now().date()):
            parser.error('calendar requires the first day of a non-future month')
        if args.action == 'wifi-scan' and not CAMERAS[args.camera].battery:
            parser.error('wifi-scan is available for battery cameras')
        if args.watch:
            cancel_when_closed()
        try:
            async with camera(args.camera) as (client, info):
                if args.action == 'calendar':
                    result = await recording_calendar(client, ROOT / 'output' / args.camera, args.date, args.months)
                elif args.action == 'wifi-scan':
                    result = await scan_battery_wifi(client)
                else:
                    result = await read_settings(client, info, CAMERAS[args.camera])
                print(json.dumps(result), flush=True)
            return 0
        except asyncio.CancelledError:
            return 2
        except Exception as e:
            print(explain(e), file=sys.stderr)
            return 1
    if args.action == 'history':
        if not args.camera or args.date is None or args.date > datetime.now().date():
            parser.error('history requires a camera and a non-future date')
        if args.watch:
            cancel_when_closed()
        try:
            # The time limit starts after the camera is connected, because waking it can take long.
            async with camera(args.camera) as (client, _), asyncio.timeout(55):
                await recordings(client, ROOT / 'output' / args.camera, day=args.date)
            return 0
        except asyncio.CancelledError:
            return 2
        except Exception as e:
            print(explain(e), file=sys.stderr)
            return 1
    if args.action == 'playback':
        try:
            await playback(args)
            return 0
        except asyncio.CancelledError:
            return 2
        except Exception as e:
            print(explain(e), file=sys.stderr)
            return 1
    if args.action == 'view':
        if not args.camera:
            parser.error('view requires --camera')
        if args.profile == 'main' and CAMERAS[args.camera].battery:
            parser.error('view --profile main is available for wired cameras')
        if args.sound is not None and not re.fullmatch(r'ReolinkManager-[0-9a-f]{32}', args.sound):
            parser.error('--sound is the name of a pipe of the viewer')
        try:
            await view(args.camera, args.profile, args.sound)
            return 0
        except asyncio.CancelledError:
            return 2
        except Exception as e:
            print(explain(e), file=sys.stderr)
            return 1
    if args.action == 'snapshot' and not args.camera:
        parser.error('snapshot requires --camera')
    if args.watch:
        cancel_when_closed()
    failed = False
    for key in [args.camera] if args.camera else [k for k, spec in CAMERAS.items() if not spec.battery]:
        try:
            if args.action == 'info':
                async with camera(key) as (client, info):
                    result = await describe(client, info, CAMERAS[key])
                failed |= bool(result['errors'])
            elif args.action == 'check':
                result = await check_live(key, args.profile)
            elif args.action == 'snapshot':
                result = await still_only(key)
                failed |= bool(result['errors'])
            else:
                result = await inspect_camera(key)
                failed |= bool(result['errors'])
        except asyncio.CancelledError:
            return 2
        except Exception as e:
            result = {'error': explain(e)}
            failed = True
        print(json.dumps({key: result}), flush=True)
    return int(failed)


if __name__ == '__main__':
    sys.exit(asyncio.run(main()))
