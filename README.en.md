# Reolink Manager

[日本語](README.md)

Reolink Manager is an unofficial read-only Windows viewer for Reolink cameras on the local network. It displays snapshots, live video, SD card recordings, and camera settings. The project is independent of Reolink.

![Reolink Manager main window showing snapshots for three cameras and a list of SD card recordings](docs/screenshots/reolink-manager-en.png)

*The screenshot uses sample camera images and a sample recording list.*

## Install and configure

1. Install the Windows versions of the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), [Python 3.14](https://www.python.org/downloads/windows/), and 64-bit [VLC](https://www.videolan.org/vlc/download-windows.html). For VLC, choose "Installer for 64bit version" from the list next to the download button. Also download FFmpeg for Windows. `ffmpeg-release-essentials.zip` from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/), which the [official FFmpeg site](https://ffmpeg.org/download.html) links to, contains the required `ffmpeg.exe` and `ffprobe.exe`.
2. Clone the source repository. From the project root, create the Python environment and build the viewer. The build creates the `app` directory. A good place for the project is inside your own user folder (`C:\Users\<your name>`), where OneDrive or a similar service does not synchronize it. [Local data](#local-data) explains why.

   ```powershell
   py -3.14 -m venv .venv
   .\.venv\Scripts\python.exe -m pip install -r requirements.txt
   dotnet publish .\Viewer\ReolinkManager.csproj -c Release -o .\app
   New-Item -ItemType Directory -Force .local
   ```

   Extract the FFmpeg zip file, and put the folder inside it whose name starts with `ffmpeg-` in the project root. The result should look like `ffmpeg-...\bin\ffmpeg.exe`. Keep only one FFmpeg folder. With two, neither is used.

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

4. Write the camera's user name and password in `credentials.txt`. These commands create the file from the example, only if it does not exist yet, and open it in Notepad.

   ```powershell
   if (-not (Test-Path .\credentials.txt)) { Copy-Item .\credentials.example.txt .\credentials.txt }
   notepad .\credentials.txt
   ```

   Edit `credentials.txt`, not the example file `credentials.example.txt`. In the last two lines, replace `ID` and `PASSWORD`, and save the file. Keep the `"` marks around them. When the viewer uses this file, it does not connect to a camera until both are replaced.

   ```text
   User name / ユーザー名: "ID"
   Password / パスワード: "PASSWORD"
   ```

   If the cameras have different logins, you can also use `.local/credentials.json`. The viewer looks for the camera's own entry, then the shared login in `credentials.json`, then `credentials.txt`. It uses only the first one it finds. Use `credentials.json` as well if your real user name is `ID` or your real password is `PASSWORD`.

   ```json
   {
     "username": "shared user name",
     "password": "shared password",
     "cameras": {
       "camera2": { "username": "camera2 user name", "password": "camera2 password" }
     }
   }
   ```

   This viewer was tested with an administrator user of the cameras (Administrator), not with a standard user (User). According to [Reolink](https://support.reolink.com/articles/900000605423-Introduction-to-Admin-Account-and-User-Account/), a standard user can use live view and playback, but cannot change camera settings. The permissions differ slightly between models, and some battery-powered cameras do not support standard users. According to reolink_aio, the library used for the communication, some things need an administrator. If a function does not work, try an administrator user.

5. For each battery-powered camera, save the UID on its own line in a file named after the camera's key, such as `.local/camera2.uid`. The UID has 16 characters, uppercase letters and digits. Find it below the QR code on the camera's label, or in the official app: tap the camera's gear icon and open Device Info ([Reolink's instructions](https://support.reolink.com/articles/900005185523-How-to-Find-the-UID-for-Your-Reolink-Device/)). Keep the UID as private as the password. The PC uses UDP port 48217. Further battery cameras use ports 48218, 48219, and so on, in the listed order. Other cameras connect over TCP port 9000. The viewer reads the UID of the other cameras when it first connects, and saves it in the same way. All of these files are local and unencrypted.

6. Launch in English.

   ```powershell
   .\app\ReolinkManager.exe --lang en
   ```

   Use `--lang ja` or omit the language argument for Japanese.

   The app shows the time of a recording exactly as the camera's own clock had it, and searches by day in the same way. The PC's clock decides what is today and the last 24 hours. Set the camera and the PC to the local time of the same place. Time zones other than Japan's were tested with a simulated camera only. A recording that was running when daylight saving time ended and the clock went back cannot be played or saved.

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
- Click a card's picture to open its live view in a large window. For cameras without a battery that provide a high-quality stream, the large window switches to it automatically. If the high quality is not available, for example while several devices are watching the same camera, the window shows the standard quality and its title says "(standard quality)". Right-click the card's picture to open the snapshot, update it, or open **Device info**. The dBm figure is green, amber, or red according to the signal strength.
  - In the large window, turn the mouse wheel over the video to zoom in or out around the mouse pointer, up to 8×. While zoomed in, drag to move the picture. The live view shows a reduced picture, so with a 4K camera, fine details are easier to see in a high-quality recording.
  - While the large window is open, the sound of the camera is played too. If the camera sends no sound, there is only the video. With several large windows open, you hear all of these cameras at once. The viewer has no mute button, so set the volume in Windows. The sound can be slightly behind the video. The live view inside a card has no sound.
- Play a recording with ▶, a double click, or Enter. In the player, click the video to pause or resume, and press F to maximize the player window or restore it. Space pauses or resumes, the left and right arrow keys move one second back or forward, and the period key (.) shows the next frame and stays paused. Esc closes the player.
  - Turn the mouse wheel over the video to zoom in or out around the mouse pointer, up to 8×. While zoomed in, drag to move the picture.
  - Right-click the video and choose **Save image** to save the frame in view as a PNG image. While zoomed in, only the part in view is saved. To save an exact frame, pause first. Images go to the same folder as saved recordings. The colors of a saved image can differ slightly from the player.
  - The sound of a recording can be slightly behind the video. In saved MP4s of hand claps, it was about 0.2 seconds behind with an RLC-810WA and about 0.3 seconds with an Argus 3 Ultra (one camera and one recording each).
- **◀** and **▶** above the recording list show the recordings one day earlier or later. The date button between them opens a calendar to choose a day. Both search the selected cameras right away, including battery cameras. The list of a past day is fetched from a camera only once a day. If the calendar has shown that a camera has no recordings on that day, the camera is not asked.
- Days with recordings are green in the calendar. For the month shown, the viewer finds these days automatically on cameras without a battery. For a battery camera, select **Check … too** in the calendar.
- Select a recording to play it. The player starts at 4K when available and tries standard quality if needed.
- **Save listed recordings** above the list saves all recordings in the list to this PC. To save just one, right-click it and choose **Save**. The first time, you choose the folder. To change it later, use **Change folder** in the save window.
  - The video and sound are saved as MP4 without re-encoding, in the quality that the camera recorded. The recordings on the camera's SD card are not changed.
  - A file is named after the start of the recording (by the camera's clock) and the camera, such as `2026-12-24_11-37-34_Entrance.mp4`. If two cameras share a label, the name from `cameras.json`, such as `camera1`, is added.
  - A recording whose file name is already in the folder counts as saved and is skipped. Nothing is overwritten. If you change a camera's label or rename a saved file, the same recording is saved again.
  - If the viewer detects that it cannot tell the recordings apart, it reports a failure and does not save the video. When a short recording follows almost immediately, its video may be included. No mixing was observed in the recordings tested on the RLC-810WA and Argus 3 Ultra.
- **Device info** on a card shows the main values. Clear **Show main items only** to show the other fields too. Each row shows the original field, the field meaning, the current value, and whether a user can change it through the official app or another supported interface. Search by field name, meaning, or value. The viewer also explains fields that the official app does not describe, based on public projects and values from real cameras. "Inferred" marks a guessed meaning, "[Template]" marks default values for functions the camera lacks, and "[Invalid]" marks meaningless numbers. These fields and the unknown ones are hidden at first. Clear **Hide template, invalid, and unknown fields** as well to show every field. A dash marks a derived value or a field whose original name is unverified.
- The device information window also shows information that the official app does not, such as the CPU load, connected users, automatic restart time, resolution choices, and the share of the picture covered by each detection area. The available items depend on the model.
- **Check Wi-Fi signal** in the device information window of a battery camera reads the connected signal and nearby signals with the same network name. The camera card shows the connected signal. If it is unavailable, the card shows the nearby range, labeled "nearby".

## When a battery camera seems to be disconnected

A sleeping battery camera can be slow to answer even when it is neither faulty nor disconnected. These results are from one **Argus 3 Ultra** (firmware `v3.0.0.6395_26042702`), measured on a local network in December 2026.

- While awake, it answered in about 0.1 seconds.
- After it had not been used for a while, it took 6 seconds to answer a broadcast on one occasion and 52 seconds on another.
- Two methods were compared four times each, about 20 seconds after the previous connection. With a broadcast alone, it answered only once, after 93 seconds. The other three times it did not answer within 120 seconds. When each IP address on the local network was also called directly (unicast), it answered in about 5 seconds all four times. The PC may have remembered the camera's MAC address from earlier traffic, which would have helped.
- On another occasion, about 10 seconds of trying to connect directly brought no answer.

If a camera does not connect at once, first wait until the viewer reports a result. It keeps trying for up to 120 seconds. It starts with a broadcast and a call to the last known IP address. If the answer is slow, it also calls each IP address on the local network, provided that it is clear which network to search and the network is not too large. It does not use Reolink's servers to wake the camera. If you are writing similar software, avoid treating a camera as disconnected after only 10 seconds or so.

Only one camera was measured, only a few times, and the cause of the delay is unknown. Whether the camera was really asleep during these measurements was not checked directly. Other models and firmware versions may behave differently.

## For developers of similar software

These findings come from developing this viewer with two RLC-810WA cameras and one Argus 3 Ultra. Other models may behave differently.

- **Firewall:** This was tested with the battery camera awake, on one PC, using a receiving port that the existing Windows Firewall rule did not cover. When the camera's IP address was called directly, no answer was received within 20 seconds, both times. When a call containing the UID was broadcast, the answer was received. The camera was also seen answering from a different UDP port than the one that was called. That is the likely reason, but it is not confirmed. Other devices on the same local network can also receive a broadcast that contains the UID. The code for this call is `UidConnection` in `camera.py`.
- **Receiving UDP:** After sending to an unused UDP port, Python's asyncio on Windows (`ProactorEventLoop`) can stop receiving on that socket. Two Python issues describe this. [The first](https://github.com/python/cpython/issues/91227) was fixed in 3.11.9, 3.12.3, and 3.13.0, and [the second](https://github.com/python/cpython/issues/127057) in 3.13.16 and 3.14.8. In a test with 3.14.2 inside one PC, receiving stopped when two or more packets were sent in a row. It did not stop with `SIO_UDP_CONNRESET` and `SIO_UDP_NETRESET` turned off for the socket. This viewer turns off both on the UDP sockets that it uses to find cameras and to communicate with battery cameras (`keep_receiving` in `camera.py`).
- **Setting values:** The cameras also return default values for functions they lack, and meaningless numbers. For example, an RLC-810WA that the official app showed as connected at 5 GHz still returned `1` as its Wi-Fi channel (`Wifi.channel`). It is safer not to show every returned value as a real setting. This viewer marks the ones that it can recognize (`assess_settings` in `camera.py`).
- **Length of recordings:** In 22 recordings from the three cameras, the real length was 0.03 to 1.98 seconds longer than in the list that the camera returns. A request that ends at the time in the list can miss the last part. To save a recording, this viewer asks for 4 more seconds and leaves out the parts that belong to the recordings before and after it (`RecordingPicker` in `camera.py`).
- **Sound delay in recordings:** The recording data from the camera has timestamps for the video, but none for the sound. This viewer sets the times of the sound from the order in which it arrives and its length. In one recording from an RLC-810WA, the data with the sound of a clap came after a frame that was 0.1 to 0.2 seconds later than the one in which the hands met. So the sound was already behind before the viewer set its time. The cause is not known. With the Argus 3 Ultra, the order of arrival was not checked.

### Using parts of the code

These parts can be copied on their own. They also need the `import` or `using` lines at the top of the file that they use. To find a part, search the file for the name of the function.

| What you want to do | Where | Copy together with | Examples of use |
|---|---|---|---|
| Calculate the share of the picture that a detection area covers, from the Base64 table that the camera returns | `area_percent` in [`extra_settings.py`](extra_settings.py) | Nothing | `test_detection_area_ignores_padding_and_rejects_unexpected_tables` in [`test_camera.py`](test_camera.py) |
| Find the IP address of a camera on the local network from its UID | [`camera.py`](camera.py), from `keep_receiving` to `find_by_uid` | The constants `EVERYONE`, `WIRED_PORT`, `SWEEP_FIRST`, `SWEEP_EVERY`, `SWEEP_LARGEST`, and `SEARCH_LIMIT` | `open_battery` (connect and log in) and `connect_wired` (find the IP address) in [`camera.py`](camera.py). `test_greeting_reaches_every_address_and_continues_with_the_one_that_answers` in [`test_camera.py`](test_camera.py) |
| Take one recording out of the received data | `RecordingPicker` in [`camera.py`](camera.py) | The exceptions `ClipUnavailable` and `ClipUnclear` | `save_clip` in [`camera.py`](camera.py). `test_whole_recording_is_taken_out_from_between_its_neighbours` in [`test_camera.py`](test_camera.py) |
| Zoom a WPF image with the wheel and move it by dragging | All of [`Viewer/LiveZoom.cs`](Viewer/LiveZoom.cs) | Nothing. If `ImplicitUsings` is off in your project, add `using System;` and `using System.Linq;` | `OpenLiveWindow` in [`Viewer/CameraPanel.xaml.cs`](Viewer/CameraPanel.xaml.cs) |

The first part can be tried without a camera. Open Python in the top folder of the repository and run this code. In this sample, the top two cells of a 2×2 detection area are active. `wAAA` is that table in Base64, and the result `50` means 50% of the picture.

```python
from extra_settings import area_percent

print(area_percent("wAAA", width=2, height=2))  # 50
```

- Copy the parts of `camera.py` that you need instead of importing the file. An import reads `.local/cameras.json` and turns off logging (Python's `logging`) in the whole program.
- The part that finds a camera by its UID runs on Windows only. It replaces internal methods of reolink_aio, so it may not work with other versions. Both parts of `camera.py` were tried only with reolink_aio 0.23.4.
- If you publish or distribute copied code, include the copyright and permission notices from [LICENSE](LICENSE). Both parts of `camera.py` contain code adapted from reolink_aio, so include [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) with them as well.

## Local data

Keep `credentials.txt`, `.local/`, `output/`, other credentials, UIDs, and private screenshots out of the repository. The viewer writes cached snapshots and recording indexes under `output/`. Playback files are temporary and stored under `.local/playback/`. The folder for saved recordings is kept in `.local/viewer.json`, and the time and kind of a failed save in `.local/save-errors.log`. When an exchange with a camera fails, the time, the action, how far it got and the names of the errors are noted in `.local/errors.log`, without IP addresses, UIDs or passwords. If the folder for saved recordings is synchronized, for example by OneDrive, the videos are also sent to the cloud. This viewer does not change camera settings or record continuously.

The settings files are not encrypted, so anyone who can read the folder can read the camera passwords and UIDs.

- A folder created directly on drive C can normally be read and changed from other accounts on the same PC.
- Your own user folder normally cannot be read from other standard accounts. Administrators of the PC can read it.
- In a folder that is synchronized, for example by OneDrive, the passwords and UIDs are also sent to the cloud.

Run the local tests with `.\.venv\Scripts\python.exe -m unittest -v test_camera`. The tests do not require cameras or their configuration.

These tests mainly check the Python code. There are almost no automatic tests for the windows in `Viewer/`. After changing a window, check that it builds with this command, then try it in the running app.

```powershell
dotnet build .\Viewer\ReolinkManager.csproj -c Release
```

A change in `Viewer/` does not reach the app in `app` until you run `dotnet publish` in step 2 of "Install and configure" again. A change in `camera.py` is also used by the app in `app` as soon as you save it.

`ReolinkManager.exe` has options for checks during development, which begin with `--verify`. `--verify` alone does not contact a camera, but the longer ones, such as `--verify-live`, can connect to the real cameras. Some of them can wake battery cameras.

## Source files

This list is for people who read or change the code. The windows are written in C#, and the communication with the cameras in Python. The windows never talk to a camera directly. They start `camera.py` as a separate process. `camera.py` contains no command that changes camera settings.

| File | Role |
|---|---|
| `camera.py` | Communication with the cameras: finding them, login, snapshots, live video, searching and receiving recordings, device information |
| `extra_settings.py` | Reads device information that the official app does not show. Used by `camera.py` |
| `test_camera.py` | Tests for `camera.py` and `extra_settings.py` |
| `Viewer/App` | Start of the viewer, and the shared look |
| `Viewer/CameraService.cs` | Starts `camera.py` and reads its results |
| `Viewer/MainWindow`, `CameraPanel`, `DayPicker` | The main window, the card of a camera, the calendar |
| `Viewer/LargeLive.cs`, `LiveZoom.cs`, `LiveSound.cs` | High quality, zoom, and sound in the large live window |
| `Viewer/PlayerWindow` | Playing recordings |
| `Viewer/SaveWindow`, `SaveFiles.cs` | Saving recordings and images |
| `Viewer/SettingsWindow`, `SettingFields.cs`, `SettingMeanings.cs` | The device information window, the original field names and whether they can be changed, the meanings of the fields |
| `Viewer/FailureLog.cs` | Notes in `.local/errors.log` |
| `Viewer/Ui.cs` | English for the Japanese text in the windows. When you add text to a window, add its translation here |

A name without `.cs` stands for two files: the layout (`.xaml`) and the behavior (`.xaml.cs`).

Some examples of where to start when something is wrong. Follow the code from left to right.

| Symptom | Reading order |
|---|---|
| An exchange with a camera fails with an error message | The time, action and steps in `.local/errors.log` → `FriendlyError` and `LoginProblem` in `CameraService.cs` → `error_code` and `explain` in `camera.py` |
| The large live window has a picture but no sound | The `sound` lines in `.local/errors.log` (written when the live view ends; without one, the camera sent no sound, or the volume in Windows is down) → `Viewer/LiveSound.cs`, `send_sound` in `camera.py` |
| A value in the device information is unavailable | `read_settings` in `camera.py` → `ShowSettings` in `SettingsWindow.xaml.cs`. The original field names are in `SettingFields.cs`, the meanings of the detailed fields in `SettingMeanings.cs` |
| No recordings appear after choosing another day | `ShowDay` and `SearchFreeCameras` in `MainWindow.xaml.cs` → `ShowKnownDay` and `SearchHistoryAsync` in `CameraPanel.xaml.cs` → `FetchedDay` and `SearchDay` in `CameraService.cs` → `recordings` in `camera.py` |
| Saving several recordings stops partway | `SaveAsync` in `SaveWindow.xaml.cs` → `FetchToSave` in `CameraPanel.xaml.cs` → `Download` in `CameraService.cs` → `playback`, `save_clip` and `error_code` in `camera.py`. Moving the file to its folder and noting failures is in `SaveFiles.cs` |

## License

The original project code is available under the [MIT License](LICENSE). Third-party dependencies and tools retain their own licenses. Camera communication uses [reolink_aio](https://github.com/starkillerOG/reolink_aio). [Neolink](https://github.com/thirtythreeforty/neolink) was consulted as a protocol reference during development. Parts of `camera.py` are adapted from reolink_aio ([THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).
