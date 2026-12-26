// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
namespace ReolinkManager;

internal static class SettingFields
{
    private static readonly Dictionary<string, (string Original, char Editable)> Fields =
        new Dictionary<string, (string, char)>(StringComparer.Ordinal)
        {
            ["name"] = ("name", '+'),
            ["model"] = ("type", '-'),
            ["hardware"] = ("hardwareVersion", '-'),
            ["firmware"] = ("firmwareVersion", '-'),
            ["build"] = ("buildDay", '-'),
            ["configuration_version"] = ("cfgVersion", '-'),
            ["device_detail"] = ("detail", '-'),
            ["item_number"] = ("itemNo", '-'),
            ["serial"] = ("serialNumber", '-'),
            ["uid"] = ("uid", '-'),
            ["clock"] = ("SystemGeneral.year / month / day / hour / minute / second", '+'),
            ["clock_offset_seconds"] = ("—", '-'),
            ["date_format"] = ("SystemGeneral.osdFormat", '+'),
            ["time_format"] = ("SystemGeneral.timeFormat", '+'),
            ["ntp_enabled"] = ("Ntp.enable", '+'),
            ["ntp_server"] = ("Ntp.server", '+'),
            ["ntp_port"] = ("Ntp.port", '+'),
            ["ntp_interval"] = ("Ntp.synchronizeInterval", '+'),
            ["login_lock"] = ("SystemGeneral.loginLock", '+'),
            ["users"] = ("UserList.User.userName / userLevel", '+'),
            ["online_users"] = ("OnlineUser.userName / userLevel / ipAddress", '-'),
            ["auto_update"] = ("AutoUpdate.enable", '+'),
            ["latest_status"] = ("OnlineNewFirmwareInfo.hasNewFirmware", '-'),
            ["smart_link"] = ("IOTBindInfoList.item", '+'),
            ["smart_link_modes"] = ("IOTBindInfoList.item.mode", '?'),
            ["scene_mode"] = ("sceneModeCfg.enable", '?'),
            ["ip"] = ("Ip.ip", '+'),
            ["net_mask"] = ("Ip.mask", '+'),
            ["net_gateway"] = ("Ip.gateway", '+'),
            ["net_mac"] = ("Ip.mac", '-'),
            ["net_dns1"] = ("Dns.dns1", '+'),
            ["net_dns2"] = ("Dns.dns2", '+'),
            ["net_dhcp"] = ("Dhcp.enable", '+'),
            ["wifi_ssid"] = ("Wifi.ssid", '+'),
            ["wifi_channel"] = ("Wifi.channel", '?'),
            ["wifi_band_policy"] = ("Wifi.freqPolicy", '+'),
            ["signal"] = ("WifiSignal.signal / NetInfo.signal", '-'),
            ["battery"] = ("BatteryInfo.batteryPercent", '-'),
            ["battery_temp"] = ("BatteryInfo.temperature", '-'),
            ["battery_state"] = ("BatteryInfo.chargeStatus", '-'),
            ["battery_level_history"] = ("—", '-'),
            ["battery_usage_history"] = ("—", '-'),
            ["sd_capacity"] = ("HddInfo.capacity / capacityM", '-'),
            ["sd_free"] = ("HddInfo.remainSize / remainSizeM", '-'),
            ["sd_formatted"] = ("HddInfo.format", '-'),
            ["sd_mounted"] = ("HddInfo.mount", '-'),
            ["overwrite_mode"] = ("RecordCfg.cycle", '+'),
            ["overwrite_choices"] = ("RecordCfg.cyclelist.item", '-'),
            ["timelapse_overwrite"] = ("timelapseCfg.overwrite", '+'),
            ["recording"] = ("Record.enable", '+'),
            ["audio"] = ("Compression.mainStream.audio", '+'),
            ["pre_seconds"] = ("RecordCfg.preRecordTime", '?'),
            ["post_seconds"] = ("RecordCfg.recordDelayTime", '+'),
            ["post_seconds_choices"] = ("RecordCfg.timeList.time", '-'),
            ["segment_minutes"] = ("RecordCfg.packageTime", '?'),
            ["ai_extend_record"] = ("aiExtendRecord.enable", '+'),
            ["osd_name"] = ("OsdChannelName.enable", '+'),
            ["osd_name_position"] = ("OsdChannelName.topLeftX / topLeftY", '+'),
            ["osd_time"] = ("OsdDatetime.enable", '+'),
            ["osd_time_position"] = ("OsdDatetime.topLeftX / topLeftY", '+'),
            ["osd_watermark"] = ("enWatermark", '+'),
            ["motion_mark"] = ("—", '?'),
            ["privacy_mask"] = ("Shelter.enable", '+'),
            ["privacy_regions"] = ("Shelter.shelterList.Shelter", '+'),
            ["image_flip"] = ("flip", '+'),
            ["image_mirror"] = ("mirror", '+'),
            ["image_day_night"] = ("DayNight.mode", '+'),
            ["day_night_state"] = ("DayNightThreshold.stat", '-'),
            ["day_night_threshold"] = ("DayNightThreshold.thresholdval.cur", '?'),
            ["day_night_threshold_min"] = ("DayNightThreshold.thresholdval.min", '-'),
            ["day_night_threshold_max"] = ("DayNightThreshold.thresholdval.max", '-'),
            ["image_flicker_enabled"] = ("PowerLineFrequency.enable", '+'),
            ["image_flicker"] = ("PowerLineFrequency.mode", '+'),
            ["image_brightness"] = ("VideoInput.bright", '+'),
            ["image_contrast"] = ("VideoInput.contrast", '+'),
            ["image_saturation"] = ("VideoInput.saturation", '+'),
            ["image_sharpness"] = ("VideoInput.sharpen", '+'),
            ["image_tint"] = ("VideoInput.hue", '?'),
            ["image_exposure"] = ("Exposure.mode", '?'),
            ["image_white_balance"] = ("Scene.mode", '?'),
            ["image_red_gain"] = ("Scene.Redgain.cur", '?'),
            ["image_blue_gain"] = ("Scene.Bluegain.cur", '?'),
            ["image_backlight"] = ("BLC.enable", '?'),
            ["image_backlight_value"] = ("BLC.backlight.cur", '?'),
            ["image_dynamic_range"] = ("BLC.dynamicrange.cur", '?'),
            ["image_noise_reduction"] = ("nr3d.enable", '?'),
            ["image_noise_strength"] = ("nr3d.value", '?'),
            ["pir"] = ("rfAlarmCfg.enable", '+'),
            ["pir_sensitivity"] = ("rfAlarmCfg.sensiValue", '+'),
            ["pir_reduce_false_alarm"] = ("rfAlarmCfg.reduceFalseAlarm", '+'),
            ["motion_sensitivity"] = ("MD.sensInfoNew.sensitivityDefault", '+'),
            ["motion_schedule"] = ("MD.sensitivityInfoList", '?'),
            ["status_led"] = ("LedState", '+'),
            ["ir_mode"] = ("LedState", '+'),
            ["light_mode"] = ("FloodlightTask.alarmMode", '+'),
            ["light_brightness"] = ("FloodlightTask.brightness_cur", '+'),
            ["light_brightness_min"] = ("FloodlightTask.brightness_min", '-'),
            ["light_brightness_max"] = ("FloodlightTask.brightness_max", '-'),
            ["light_seconds"] = ("FloodlightTask.duration", '?'),
            ["light_detect_types"] = ("FloodlightTask.detectType", '+'),
            ["light_schedule"] = ("FloodlightTask.lightAlarmSchedule", '+'),
            ["audio_volume"] = ("AudioCfg.volume", '+'),
            ["audio_noise_enabled"] = ("aiDenoise.enable", '?'),
            ["audio_noise_level"] = ("aiDenoise.level", '?'),
            ["siren"] = ("AudioTask.enable", '+'),
            ["push"] = ("PushTask.enable", '+'),
            ["push_interval"] = ("PushCfg.interval", '+'),
            ["push_rich"] = ("PushCfg.richNotificationEnable", '+'),
            ["push_critical"] = ("—", '?'),
            ["push_sound"] = ("—", '?'),
            ["push_snooze"] = ("—", '?'),
            ["email"] = ("EmailTask.enable", '+'),
            ["email_recipient_count"] = ("Email.address1 / address2 / address3", '-'),
            ["email_host"] = ("Email.smtpServer", '+'),
            ["email_port"] = ("Email.smtpPort", '+'),
            ["email_ssl"] = ("Email.ssl", '+'),
            ["email_interval"] = ("Email.interval", '+'),
            ["email_auth"] = ("Email.emailAuthType", '+'),
            ["email_auth_status"] = ("Email.emailAuthStatus", '-'),
            ["ftp"] = ("FtpTask.enable", '+'),
            ["ftp_server_configured"] = ("Ftp.server", '-'),
            ["ftp_host"] = ("Ftp.server", '+'),
            ["ftp_port"] = ("Ftp.port", '+'),
            ["ftp_anonymous"] = ("Ftp.nonymous", '+'),
            ["ftp_require_tls"] = ("Ftp.onlyFtps", '+'),
            ["ftp_remote_dir"] = ("Ftp.remoteDir", '+'),
        };

    internal static (string Original, char Editable) Get(string key)
    {
        if (Fields.TryGetValue(key, out var field)) return field;
        if (key.StartsWith("port_", StringComparison.Ordinal))
        {
            var suffix = key[5..];
            bool number = suffix.EndsWith("_number", StringComparison.Ordinal);
            string service = number ? suffix[..^7] : suffix;
            string tag = char.ToUpperInvariant(service[0]) + service[1..] + "Port";
            return ($"{tag}.{service}{(number ? "Port" : "Enable")}", service == "server" && !number ? '?' : '+');
        }
        foreach (string stream in new[] { "main", "sub" })
        {
            if (!key.StartsWith(stream + "_", StringComparison.Ordinal)) continue;
            var (name, editable) = key[(stream.Length + 1)..] switch
            {
                "size" => ("width / height", '+'),
                "codec" => ("videoEncType", '?'),
                "fps" => ("frame", '+'),
                "kbps" => ("bitRate", '+'),
                "gop" => ("gop.cur", '?'),
                _ => ("", '?')
            };
            if (name.Length > 0) return ($"Compression.{stream}Stream.{name}", editable);
        }
        foreach (string target in new[] { "people", "vehicle", "dog_cat" })
        {
            if (key == target) return ($"AiDetectCfg[{target}].sensitivity", '+');
            if (key.StartsWith(target + "_", StringComparison.Ordinal))
            {
                var suffix = key[(target.Length + 1)..];
                return ($"AiDetectCfg[{target}].{(suffix == "delay" ? "stayTime" : suffix)}", '+');
            }
        }
        return ("—", '?');
    }
}
