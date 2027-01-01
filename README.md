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
  Windows treats such a cable as a public network and blocks Ferry on it. When that happens, **Available now** shows an **Allow** button. Press it on both PCs. It adds one firewall rule for Ferry, limited to cable addresses (169.254.x.x).
- **Address:** type the other PC's address when a network blocks discovery.
- **Browser link:** turn it on and scan the QR code or open the link on a device without Ferry. The link stops working when you turn it off.

Ferry lists the connections that are available now and sends over the fastest path to each device. If that path fails, it moves to the next one and carries on from the same point. Speeds come from what each adapter reports (Wi-Fi is halved, as it rarely reaches its advertised rate) and use the slower end of the path.

A path that failed is tried last for the next minute. A faster connection plugged in during a transfer is used from the next transfer.

Click a connection under **Available now** to use it first instead; the others stay as backups. Your choice applies to new transfers until you undo it or close Ferry.

**Test speeds** sends three seconds of throwaway data over each connection in turn, to the selected devices or all of them. Ferry uses the measured speeds to pick the fastest for the next 30 minutes. Real files can be slower if a disk can't keep up.

## Transfers

Transfers are grouped into sending, receiving and finished. **Show files** lists the files and folders that were sent, and **Show every file** also looks inside the folders.

<img src="docs/send.png" alt="The light theme, with files ready to send to a chosen PC" width="720">

## Mini mode

<img src="docs/mini.png" alt="Mini mode, listing what is being sent and received" width="300">

The small window icon at the top turns Ferry into a widget in the top-right corner that stays above other apps. Drop files on a device to send them at once, or click a device to choose files. Requests can be accepted there too. While a device is busy, click its arrow to see the files and folders being sent and received.

## Security

- App-to-app transfers use TLS with a permanent key on each device. Every file is checked with SHA-256.
- Both PCs show the same nine-digit code for each other. Compare them before choosing Trust.
- The browser link uses plain HTTP, so others on the same network could intercept it. Use it on networks you trust.

## Build

Needs the .NET 10 SDK and the Windows SDK signing tools.

    .\build.ps1
    .\build.ps1 -Thumbprint <certificate thumbprint>

The finished app is `dist\Ferry.exe`.

## Layout

- `core/` finds devices, sends, receives and runs the browser link. Nothing in it depends on the Windows interface.
- `app/` is the Windows window (`MainWindow.cs`) and the interface (`ui.html`).
- `tests/` runs real engines against each other, including dropped connections.

Ports: TCP 48620 (transfers), TCP 48621 (browser link), UDP 48619 (discovery).
Settings are kept in `%LOCALAPPDATA%\Ferry`.

## License

[MIT](LICENSE). Ferry uses [QRCoder](https://github.com/codebude/QRCoder) (MIT) and [Microsoft WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2).
