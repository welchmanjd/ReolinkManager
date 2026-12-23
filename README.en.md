# Reolink Manager

[日本語](README.md)

Reolink Manager is an unofficial read-only Windows viewer for Reolink cameras on the local network. It displays snapshots, live video, SD card recordings, and camera settings. The project is independent of Reolink.

![Reolink Manager main window showing snapshots for three cameras and a list of SD card recordings](docs/screenshots/reolink-manager-en.png)

*The screenshot uses sample camera images and a sample recording list.*

## Install and configure

1. Install the Windows .NET 10 SDK, Python 3.14, and 64-bit VLC. Extract an FFmpeg build containing `ffmpeg.exe` and `ffprobe.exe` to an `ffmpeg-*/bin` directory under the project root.
2. Clone the source repository. From the project root, create the Python environment and build the viewer. The build creates the `app` directory.

   ```powershell
   py -3.14 -m venv .venv
   .\.venv\Scripts\python.exe -m pip install -r requirements.txt
   dotnet publish .\Viewer\ReolinkManager.csproj -c Release -o .\app
   New-Item -ItemType Directory -Force .local
   ```

3. Save a UTF-8 file at `.local/cameras.json`. List any number of cameras in any order. The viewer shows them in the same order. The IP addresses and names below are examples.

   ```json
   {
     "cameras": {
       "camera1": { "ip": "192.0.2.10", "name": "Camera 1", "model": "RLC-810WA", "label": "Camera 1" },
       "camera2": { "ip": "192.0.2.11", "name": "Camera 2", "model": "Argus 3 Ultra", "label": "Camera 2" }
     },
     "battery_wifi_ssid": "Example Wi-Fi"
   }
   ```

   | Field | Meaning |
   |---|---|
   | `camera1` and so on | A unique key for each camera. Use up to 32 letters, digits, `-`, or `_`. The key also names the local data folder |
   | `ip` | Required. The camera's LAN address, as shown in the official app |
   | `model` | The model name. If present, it must match the connected device. Omit it for untested models |
   | `name` | The name stored on the camera. If present, it must match the connected device. Optional |
   | `label` | The name shown in the viewer. Without it, the viewer shows a number such as Camera 1 |
   | `battery` | Set to `true` for a battery-powered camera of an untested model |
   | `battery_wifi_ssid` | The network name used by the Wi-Fi signal check. Without it, the check uses the network that the camera is connected to |

4. Save the camera login in `.local/credentials.json`. The top-level login applies to all cameras. A camera with its own entry uses only that entry.

   ```json
   {
     "username": "shared user name",
     "password": "shared password",
     "cameras": {
       "camera2": { "username": "camera2 user name", "password": "camera2 password" }
     }
   }
   ```

5. For each battery-powered camera, save the UID on its own line in a file named after the camera's key, such as `.local/camera2.uid`. The PC uses UDP port 48217. Further battery cameras use ports 48218, 48219, and so on, in the listed order. Other cameras connect over TCP port 9000. The viewer reads the UID of the other cameras when it first connects, and saves it in the same way. All of these files are local and unencrypted.

6. Launch in English.

   ```powershell
   .\app\ReolinkManager.exe --lang en
   ```

   Use `--lang ja` or omit the language argument for Japanese. Dates and recording-day searches use Japan Standard Time (UTC+09:00) in both languages.

## When a camera's IP address changes

You do not need to change any settings. The router assigns the cameras' IP addresses, so they can change. The viewer uses the UID to look for the camera on the local network, and checks that it is the same camera before using it.

- **Battery cameras:** The viewer looks for the camera by its UID on every connection. The camera may be asleep, so if it does not answer, the viewer also calls each address on the local network in turn.
- **Other cameras:** The viewer looks for the camera by its UID when the usual address does not work. It must have connected once before the address changed, so that the UID is saved.

The address that was found is saved in a file for each camera, such as `.local/camera1.address`. `cameras.json` is not changed. If you correct `ip` in `cameras.json`, that address takes precedence.

If a camera is not found, check that it is powered on and connected to the same network as the PC. A camera cannot be found on a network that keeps devices apart, such as a guest Wi-Fi network. After replacing the router, connect both the PC and the cameras to the new one. If the PC is on several networks at once, for example with a VPN, a camera can be harder to find. Disconnect the VPN and try again.

After replacing a camera with another unit, delete that camera's `.uid` and `.address` files in `.local`. For a battery camera, create the `.uid` file again with the new UID.

## Windows Firewall

This viewer does not change Windows settings, and normally needs no Windows Firewall rule.

Versions up to 0.11.1 could need a rule for UDP port 48217 to reach a battery camera. If you added one yourself, you can remove it after checking that this version reaches the battery camera.

## Supported models

**RLC-810WA** and **Argus 3 Ultra** are tested.

Other models can be configured, but they are untested. The viewer labels them "Untested". Some functions, or the connection itself, may not work.

## Use

- **Update image** on a card gets that camera's snapshot. For a battery camera it gets the snapshot, device information, and the last 24 hours of SD recordings together, so the camera is woken as few times as possible. **Refresh** at the top right gets the snapshot, device information, and recordings of each camera. Group actions skip the battery camera by default. Use **Include battery camera** to include it.
- A sleeping battery camera can take a while to answer. While connecting, the viewer shows the seconds waited and keeps trying for up to 120 seconds. A battery camera's live view stops three minutes after the video appears.
- Click a card's picture to open its live view in a large window. Right-click the picture to open the snapshot, update it, or open **Device info**. The dBm figure is green, amber, or red according to the signal strength.
- Play a recording with ▶, a double click, or Enter. In the player, click the video to pause or resume, and press F to maximize the player window or restore it. Space pauses or resumes, the left and right arrow keys move one second back or forward, and the period key (.) shows the next frame and stays paused. Esc closes the player.
- **Find recording dates** lists dates with recordings over the latest 12 months. Use **Find older dates** to go back in 12-month blocks. Select a recording to play it. The player starts at 4K when available and tries standard quality if needed.
- **Device info** on a card shows the main values. Clear **Show main items only** to show the other fields too. Each row shows the original field, the field meaning, the current value, and whether a user can change it through the official app or another supported interface. Search by field name, meaning, or value. The viewer also explains fields that the official app does not describe, based on public projects and values from real cameras. "Inferred" marks a guessed meaning, "[Template]" marks default values for functions the camera lacks, and "[Invalid]" marks meaningless numbers. These fields and the unknown ones are hidden at first. Clear **Hide template, invalid, and unknown fields** as well to show every field. A dash marks a derived value or a field whose original name is unverified.
- The device information window also shows information that the official app does not, such as the CPU load, connected users, automatic restart time, resolution choices, and the share of the picture covered by each detection area. The available items depend on the model.
- **Check Wi-Fi signal** in the device information window of a battery camera reads the connected signal and nearby signals with the same network name. The camera card shows the connected signal. If it is unavailable, the card shows the nearby range, labeled "nearby".

## Local data

Keep `.local/`, `output/`, credentials, UIDs, and private screenshots out of the repository. The viewer writes cached snapshots and recording indexes under `output/`. Playback files are temporary and stored under `.local/playback/`. This viewer does not change camera settings or record continuously.

Run the local tests with `.\.venv\Scripts\python.exe -m unittest -v test_camera`. The tests do not require cameras or their configuration.

## License

The original project code is available under the [MIT License](LICENSE). Third-party dependencies and tools retain their own licenses. Camera communication uses [reolink_aio](https://github.com/starkillerOG/reolink_aio). [Neolink](https://github.com/thirtythreeforty/neolink) was consulted as a protocol reference during development.
