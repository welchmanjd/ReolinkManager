# SPDX-License-Identifier: MIT
# Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
"""Read device information that the official app does not show.

Every command in this file only reads. Results keep the device values. The viewer adds the meanings.
"""
from base64 import b64decode
from math import ceil


def fields(*wanted):
    """Read elements by path. A tuple is a name followed by the paths whose values it joins with spaces."""
    def parse(root):
        result = {}
        for field in wanted:
            name, paths = (field[0], field[1:]) if isinstance(field, tuple) else (field.replace('/', '.'), (field,))
            texts = [(root.findtext(f'.//{path}') or '').strip() for path in paths]
            if all(texts):
                result[name] = ' '.join(texts)
        return result
    return parse


def all_texts(name, path):
    def parse(root):
        texts = [(node.text or '').strip() for node in root.findall(f'.//{path}')]
        return {name: ','.join(filter(None, texts))} if any(texts) else {}
    return parse


def together(*parsers):
    return lambda root: {name: text for parse in parsers for name, text in parse(root).items()}


def online_users(root):
    """List the sessions on the camera, including this one."""
    users = []
    for row in root.findall('.//OnlineUserList/OnlineUser'):
        name, level, address = (row.findtext(tag) or '' for tag in ('userName', 'userLevel', 'ipAddress'))
        if name:
            role = {'1': '管理者', '2': 'ユーザー'}.get(level, f'種別 {level}' if level else '種別未取得')
            users.append(f'{name}（{role}） {address}'.strip())
    return {'online_users': '\n'.join(users)} if users else {}


def permissions(root):
    result = {}
    for section in root.findall('.//AbilityInfo/*'):
        texts = [(node.text or '').strip() for node in section.findall('.//abilityValue')]
        if any(texts):
            result[f'AbilityInfo.{section.tag}'] = ', '.join(filter(None, texts))
    return result


def stream_choices(root):
    result = {}
    for kind in ('mainStream', 'subStream'):
        tables = [table for table in root.findall('.//StreamInfo/encodeTable') if table.findtext('type') == kind]
        sizes = [' '.join(table.findtext(path) or '0' for path in ('resolution/width', 'resolution/height', 'videoEncType'))
                 for table in tables]
        if sizes:
            result[f'encodeTable[{kind}].resolution / videoEncType'] = ','.join(dict.fromkeys(sizes))
        for field in ('framerateTable', 'defaultFramerate', 'bitrateTable', 'defaultBitrate'):
            texts = list(dict.fromkeys(filter(None, (table.findtext(field) for table in tables))))
            if len(texts) == 1:  # The choices can depend on the resolution. Never show one of several as the choice.
                result[f'encodeTable[{kind}].{field}'] = texts[0]
    return result


def area_percent(table, width, height, columns=0, rows=0):
    """Measure how much of the detection grid is active. The table holds one bit per cell, row by row."""
    if not (0 < width <= 1024 and 0 < height <= 1024):
        return None
    columns, rows = columns or width, rows or height
    try:
        bits = ''.join(f'{byte:08b}' for byte in b64decode(table, validate=True))
    except ValueError:
        return None
    if columns < width or rows < height or len(bits) != ceil(columns * rows / 24) * 24:
        return None
    active = sum(bits[row * columns:row * columns + width].count('1') for row in range(height))
    return round(active * 100 / (width * height))


def _area(section, table_path):
    numbers = []
    for path in ('width', 'height', 'scope/columns', 'scope/rows'):
        text = section.findtext(path) or '0'
        numbers.append(int(text) if text.isdecimal() else 0)
    return area_percent((section.findtext(table_path) or '').strip(), *numbers)


def motion_area(root):
    section = root.find('.//MD')
    if section is None:
        return {}
    result = fields('MD/usepir', ('MD.width / height', 'MD/width', 'MD/height'))(root)
    if (percent := _area(section, 'scope/valueTable')) is not None:
        result['MD.scope.valueTable'] = str(percent)
    return result


def ai_detection(kind, settings=False):
    """Read the detection area, and the settings of a target that the app does not list."""
    def parse(root):
        section = root.find('.//AiDetectCfg')
        if section is None:
            return {}
        result = {}
        if settings:
            for field in ('sensitivity', 'stayTime'):
                if text := section.findtext(field):
                    result[f'AiDetectCfg[{kind}].{field}'] = text
        if (percent := _area(section, 'area')) is not None:
            result[f'AiDetectCfg[{kind}].area'] = str(percent)
        return result
    return parse


def image_changes(current, default):
    """Compare the picture settings with the defaults of the camera."""
    def leaves(root):
        values = {}

        def walk(node, path):
            for child in node:
                walk(child, path + (child.tag,))
            if not len(node):
                values[path] = (node.text or '').strip()
        for section in root:
            walk(section, ())
        return values
    old, new = leaves(default), leaves(current)
    if not old or not new:
        return {}
    changes = ['.'.join(path) + f' {old[path] or "-"} {text or "-"}' for path, text in new.items()
               if path in old and old[path] != text and ' ' not in old[path] + text]
    return {'VideoInput / InputAdvanceCfg': ','.join(changes) or 'none'}


HOST, CHANNEL = None, 0
# The group names the place in the settings window. Cameras refuse the commands that they do not know.
EXTRA_READS = (
    ('performance', 122, HOST, fields('PerformanceInfo/cpuUseRate', 'PerformanceInfo/netDataRate', 'PerformanceInfo/codeRate')),
    ('maintenance', 101, HOST, fields('AutoReboot/enable', (
        'AutoReboot.weekDay / hour / minute', 'AutoReboot/weekDay', 'AutoReboot/hour', 'AutoReboot/minute'))),
    ('maintenance', 106, HOST, fields('Dst/enable', *(
        (f'Dst.{edge}Month / WeekIndex / Weekday / Hour / Minute',
         *(f'Dst/{edge}{part}' for part in ('Month', 'WeekIndex', 'Weekday', 'Hour', 'Minute'))) for edge in ('start', 'end')))),
    ('permissions', 151, HOST, permissions),
    ('remote', 210, HOST, fields('PTOP/enable')),
    ('remote', 97, HOST, fields('Upnp/enable')),
    ('remote', 40, HOST, fields('Ddns/enable', 'Ddns/ddnsType')),
    ('remote', 268, HOST, fields('CloudBindInfo/binded', 'CloudBindInfo/clientType')),
    ('remote', 93, HOST, fields('LinkType/type')),
    ('remote', 511, HOST, fields('accessUserList/maxAccessUserNum', 'accessUserList/availableAbility')),
    ('scene', 603, HOST, all_texts('sceneListID.id', 'sceneListID/id')),
    ('stream_choices', 146, HOST, stream_choices),
    ('record_config', 507, CHANNEL, fields('RecEncCfg/enable', 'RecEncCfg/pwdValid')),
    ('image', 228, CHANNEL, fields(('Crop.topLeftX / topLeftY / cropWidth / cropHeight', *(
        f'Crop/{part}' for part in ('topLeftX', 'topLeftY', 'cropWidth', 'cropHeight'))))),
    ('ptz', 332, CHANNEL, fields('PtzGuard/benable', 'PtzGuard/timeout')),
    ('ptz', 433, CHANNEL, fields('ptzCurPos/pPos', 'ptzCurPos/tPos')),
    ('ptz', 434, CHANNEL, fields('trackLimit/leftLimit', 'trackLimit/rightLimit')),
    ('led', 208, CHANNEL, fields('LedState/IRLedBrightness', 'LedState/ledVersion')),
    ('sound', 264, CHANNEL, fields('audioCfg/preAlarm', 'audioCfg/audioSelect', 'audioCfg/audioListId', 'audioCfg/timeout')),
    ('sound', 347, CHANNEL, together(all_texts('audioFileInfo.fileName', 'audioFileInfo/fileName'), fields('audioFileInfo/type'))),
    ('sound', 10, CHANNEL, fields(
        'TalkAbility/duplexList/duplex', *(f'TalkAbility/audioConfigList/audioConfig/{part}' for part in (
            'audioType', 'sampleRate', 'samplePrecision', 'soundTrack')))),
    ('sleep', 574, CHANNEL, fields('sleepState/sleep', 'sleepState/mode')),
)
