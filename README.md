# Ferry

Sends files and folders directly between Windows PCs. No account, cloud or server.

![Ferry sending files to one PC while receiving from it](docs/main.png)

## Get started

1. Download `Ferry.exe` from [Releases](https://github.com/Emmanuelosa/ferry/releases/latest). It is the whole app, so there is nothing to install.
2. Open it on each PC. If Windows Firewall asks, allow access; otherwise other PCs can't reach it.
3. Drop files on a device to send them.

The info button at the top opens a picture guide to everything Ferry does.

<img src="docs/guide.png" alt="The built-in guide, showing how to send files in three steps" width="720">

Ferry runs on 64-bit Windows 10 and 11 and needs the WebView2 Runtime, which Windows 11 includes. It is self-signed for now, so Windows may warn about an unknown publisher the first time.

## Ways to connect

- **Same network:** devices appear on their own.
- **Network cable:** join two PCs with an Ethernet or Thunderbolt cable. They appear after Windows gives the link an address, which can take a minute.
  Windows treats such a cable as a public network and blocks Ferry on it. When that happens, **Connections** shows an **Allow** button. Press it on both PCs. It adds one firewall rule for Ferry, limited to cable addresses (169.254.x.x).
- **Address:** type the other PC's address when a network blocks discovery.
- **Phones:** scan a QR code for Wi-Fi, or plug in a USB cable. See [Phones](#phones).

Ferry lists the connections that are available now and sends over the fastest path to each device. If that path fails, it moves to the next one and carries on from the same point. Speeds come from what each adapter reports (Wi-Fi is halved, as it rarely reaches its advertised rate) and use the slower end of the path.

A path that failed is tried last for the next minute. A faster connection plugged in during a transfer is used from the next transfer.

Click a connection under **Connections** to use it first instead; the others stay as backups. Your choice applies to new transfers until you undo it or close Ferry.

**Test speeds** sends three seconds of throwaway data over each connection in turn, to the selected devices or all of them. Ferry uses the measured speeds to pick the fastest for the next 30 minutes. Real files can be slower if a disk can't keep up.

## Transfers

Transfers are grouped into sending, receiving and finished. **Show files** lists the files and folders that were sent, and **Show every file** also looks inside the folders.

<img src="docs/send.png" alt="The light theme, with files ready to send to a chosen PC" width="720">

To take an old PC or phone off the list, press **Remove** on its card while it is offline.

## Phones

View and copy a phone's files from the PC, and send files and folders to the phone. On Android, use the Ferry app. Without it, the phone's browser or a USB cable works too.

<img src="docs/phone-files.png" alt="A phone's camera folder opened in Ferry, with two files selected" width="560">

**Android app:** turn on **Phone link** and scan the code with the phone's camera. On the page that opens, install the app, come back to the page and tap **Connect the app**. In the app, allow access to all files. The PC can then view every folder, including Download and memory cards, and the phone stays connected with its screen off. Files you send to it are saved in `Download/Ferry` without a tap. To send from the phone, use **Share** in any app and choose Ferry.

The app comes from your own PC, not from a store, so Android asks you to allow the install. It shows a notification while it is connected, and uses some battery. Tap **Disconnect** when you don't need it.

**Over Wi-Fi without the app:** scan the same code. On the page, tap **Choose a folder** to let the PC view it, and keep the page open and the screen on while you copy. Browsers can't open some folders, such as Download. The page can also send files or a whole folder to the PC by itself.

**Over a USB cable:** plug the phone in and unlock it. On Android, tap the USB notification and choose **File transfer**. On iPhone, tap **Trust** or **Allow**.

Either way, the phone appears under **Devices**. Click **View files** to open its folders, select what you need and press **Copy to this PC**. To send to the phone, drop files on its card:

- With the app they are saved right away.
- On the phone's page they wait until you tap **Download**. A folder arrives as a zip file.
- Over USB they are copied into `Download/Ferry` on an Android phone. iPhones don't accept files this way, so use Wi-Fi.

<img src="docs/phone.png" alt="The page on the phone" width="300">

Ferry can't delete, rename or replace anything on the phone. The phone can't see the PC's files, only the ones you send to it.

Each code connects one phone, which stays connected until you remove it in Ferry. Save the page to the phone's home screen to open it next time without scanning. If the PC's address has changed, scan again.

## Mini mode

<img src="docs/mini.png" alt="Mini mode, listing what is being sent and received" width="300">

The small window icon at the top turns Ferry into a widget in the top-right corner that stays above other apps. Drop files on a device to send them at once, or click a device to choose files. Requests can be accepted there too. While a device is busy, click its arrow to see the files and folders being sent and received.

## Security

- App-to-app transfers use TLS with a permanent key on each device. Every file is checked with SHA-256.
- Both PCs show the same nine-digit code for each other. Compare them before choosing Trust.
- The Android app uses an encrypted connection and checks that it is talking to your PC. A PC you connect can view all of the phone's shared storage until you tap **Disconnect** or remove it.
- The phone's web page, which also hands over the app and its connection code, uses plain HTTP, because browsers reject self-made certificates. Someone able to intercept traffic on the same network could read or change what is sent. Use it on networks you trust, and turn it off on others.

## Build

Needs the .NET 10 SDK and the Windows SDK signing tools.

    .\build.ps1
    .\build.ps1 -Thumbprint <certificate thumbprint>

The finished app is `dist\Ferry.exe`.

## Layout

- `core/` finds devices, sends, receives and runs the phone link. Nothing in it depends on the Windows interface.
- `android/` is the Android app. `android/build.ps1` builds it with the Android SDK, and `build.ps1` then puts it inside `Ferry.exe`.
- `app/` is the Windows window (`MainWindow.cs`) and the interface (`ui.html`).
- `tests/` runs real engines against each other, including dropped connections.

Ports: TCP 48620 (transfers), TCP 48621 (phone page), TCP 48622 (Android app), UDP 48619 (discovery).
Settings are kept in `%LOCALAPPDATA%\Ferry`.

## License

[MIT](LICENSE). Ferry uses [QRCoder](https://github.com/codebude/QRCoder) (MIT) and [Microsoft WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2).
