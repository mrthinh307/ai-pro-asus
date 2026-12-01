# AI Pro ASUS

A portable Windows desktop tool for checking MyASUS Gemini AI Pro eligibility and redeeming an eligible device's offer. The interface, application messages, and diagnostic logs are in English.

![English application preview](docs/ui_preview.png)

## Download and run

1. Open [Releases](https://github.com/mrthinh307/ai-pro-asus/releases/latest).
2. Download **GeminiBenefitTool_Portable_x64.zip** (not GitHub's source-code ZIP).
3. Extract the entire archive to a writable folder.
4. Run **GeminiBenefitTool.exe**. Keep the DLL files next to the EXE.

No application installer, SDK, Visual Studio, or MyASUS installation is required to run the portable package.

**System requirements:** Windows 10/11 x64, .NET Framework 4.8 or later, and Microsoft Edge WebView2 Runtime for the embedded ASUS sign-in page. These Windows runtimes are not bundled. If missing, install the [.NET Framework runtime](https://dotnet.microsoft.com/download/dotnet-framework/net48) or [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). Internet access is required for ASUS services.

## Use

1. Enter your device serial number (SN) and check eligibility. The model is looked up automatically; it can also be entered manually.
2. Sign in to your ASUS account.
3. Enter the verification code (CN) from the device label and click **Redeem**.
4. Copy the returned Google One activation link or open it in your browser.

When a redemption failure is logged with `Exception=`, including an empty value, the app enables **Auto retry (:05/:35)**. An active loop continues without starting a second loop. Without a valid token it waits for the configured token windows; with a valid token it retries approximately every 4.2 seconds. Click **Stop retry** to cancel. Successful redemption ends the loop. Server-side eligibility and quota restrictions still apply.

## Privacy and local files

Session tickets and cached tokens are encrypted with Windows DPAPI for the current Windows user. Runtime files are stored in the `data/` folder beside the EXE. Successful redemption links are saved in `data/redeemed_links.txt`.

Raw server responses may contain device/account information and may use the server's own language. Review logs before sharing them. Release ZIPs exclude runtime data, credentials, logs, and browser profiles.

## Build from source

```powershell
git clone https://github.com/mrthinh307/ai-pro-asus.git
cd ai-pro-asus
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-StandaloneLibs.ps1
```

The build script installs missing .NET SDK 8 and .NET Framework 4.8 Developer Pack prerequisites through winget. Installation may require administrator approval. It obtains vendor DLLs from an installed MyASUS package or the portable GitHub release, patches them for standalone use, builds the WPF app, runs the offline self-test, and packages the portable release.

Outputs:

- `dist/GeminiBenefitTool/GeminiBenefitTool.exe`
- `dist/GeminiBenefitTool_Portable_x64.zip`

Close an instance running from the output folder before rebuilding. Other installations are not terminated by the build script.

## Credits and license

Based on [orval66666-source/myasus-gemini-benefit-tool](https://github.com/orval66666-source/myasus-gemini-benefit-tool). Original history and MIT copyright notices are preserved. This edition adds an English interface, automatic retry after redemption failure, and setup fixes.

Project source is licensed under [MIT](LICENSE). ASUS and other third-party runtime libraries remain subject to their respective licenses. This is an unofficial project, not affiliated with ASUS or Google. Use it only with devices and accounts you are authorized to access.
