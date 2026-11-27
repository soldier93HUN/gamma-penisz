# Gamma Penisz

Gamma Penisz is a Windows 11 utility for adjusting desktop brightness, contrast, and gamma across compatible SDR monitors. It uses a native WinUI 3 interface and keeps presets and preferences on your PC.

## Download

Get the latest Windows x64 build from [GitHub Releases](https://github.com/soldier93HUN/gamma-penisz/releases/latest). Extract the portable ZIP to a writable folder and run `GammaPenisz.exe`. The portable build includes the .NET and Windows App SDK runtimes. **Start with Windows** requires the installed MSIX.

## Use it

1. On **Displays**, select a monitor. **Identify** shows which screen corresponds to each number on the map.
2. Adjust all channels together or pick Red, Green, or Blue. Changes preview live. If the driver rejects a gamma setting, the app keeps a verified value in range when possible. Click **Apply** to keep the preview. **Revert**, Escape, or 15 seconds without changes restores the previous applied color.
3. Click the save icon on **Displays** or **New preset** on **Presets**, name the preset, and choose the monitors. You can save a verified live adjustment directly. On **Presets**, click **Record shortcut**, press the keys together, and save. The adjacent arrow lets you choose the key and modifiers manually or select **Unassigned** to clear it.
4. In **Settings**, assign **Next preset** to cycle the saved order. Turn on **Hide to tray when minimized** if you want the minimize button to send the window to the tray too. **Start with Windows** enables sign-in launch. Select a preset at sign-in if you want colors applied automatically.

Click **X** to hide the window in the system tray. Global shortcuts continue to work while it is hidden. Click the tray icon to reopen the window, or right-click it and choose **Quit** to exit.

**Restore original color** restores the display calibration recorded before Gamma Penisz adjusted it. The built-in **Default settings** preset applies the restore across displays and has its own assignable shortcut. **Quit** in the tray attempts the same restore on all displays still using a Gamma Penisz adjustment. If Windows or another app has changed the current ramp, Gamma Penisz preserves that change.

## Build and run

Use Windows 11 24H2 or later on x64, .NET SDK 10.0.201 or a later .NET 10 feature band, and the Windows SDK 10.0.26100 tools. The project uses Windows App SDK 2.7.0.

```powershell
dotnet restore GammaApp.sln -p:Platform=x64 --locked-mode
dotnet build GammaApp.sln --no-restore -p:Platform=x64
dotnet test tests/GammaApp.Tests/GammaApp.Tests.csproj
```

Build and launch the local preview from a writable folder.

```powershell
dotnet build src/GammaApp/GammaApp.csproj -p:Platform=x64 -p:GammaAppLocalPreview=true -o artifacts/gamma-penisz-1.3
& .\artifacts\gamma-penisz-1.3\GammaPenisz.exe
```

The local preview stores data in `PreviewData` next to the executable. Windows startup registration requires the installed MSIX.

### Build an MSIX

```powershell
$packageDir = Join-Path (Get-Location) 'artifacts\packages\'
dotnet build src/GammaApp/GammaApp.csproj -c Release -p:Platform=x64 `
    -p:GenerateAppxPackageOnBuild=true -p:UapAppxPackageBuildMode=SideloadOnly `
    "-p:AppxPackageDir=$packageDir"
```

For developer deployment, sign the generated x64 MSIX using the Windows SDK's `signtool sign /fd SHA256` and a code-signing certificate whose subject matches `CN=GammaApp` in the package manifest. Windows must already trust the signing certificate. Install the MSIX with `Add-AppxPackage -Path <package>`, using the x64 Windows App Runtime from the generated `Dependencies` folder if required. Use a publisher-trusted certificate and timestamp for distribution.

## Display compatibility

Brightness adjusts the desktop color signal through the graphics driver. The curve applies contrast around the midpoint, adds brightness, clamps the result to the valid output interval, and applies the selected gamma. Gamma Penisz composes this curve with the captured display calibration. Windows and graphics drivers may reject extreme curves or reset them when display modes change.

Gamma Penisz detects HDR, active Advanced Color, and mirrored output through Windows display configuration. It disables adjustments when the output is incompatible or its color mode is unknown. Monitor names can repeat. Each saved adjustment is keyed by the Windows monitor device path.

## Hardware verification

The local preview was exercised on Windows build 26300 with an extended Acer VG240Y and LG Pro 27UD-10. The system reported AMD Radeon RX 7900 XT driver 32.0.32029.2010 and AMD Radeon Graphics driver 32.0.21045.29003. A 1.05 gamma preview changed only its target ramp on each monitor. Readback confirmed restoration after timeout, Escape, and closing the app. Preset saving, shortcut application, minimizing to the tray, and reopening the existing instance were exercised on the same system.

Version 1.1 was also checked on the 3840 × 2160 display at 175% scaling. The window reported PerMonitorV2 awareness. Two slider edits changed the target ramp before Apply, and Escape restored the last applied ramp. The Displays save icon opened the preset dialog.

Version 1.2 was verified on the LG display by requesting gamma 4.50 from 1.0. The editor reported that the driver rejected 4.50 and retained 4.45. The save icon opened the preset dialog during the live preview.

- On two extended SDR monitors, adjust a slider on each without clicking Apply. Confirm the adjustment is live, the other screen stays unchanged, and Escape or the countdown restores the previous color. Repeat for identical monitor models when available.
- Set different values on the two monitors and save one preset. Apply it from the preset page and from a global shortcut while hidden. Confirm the app reports partial results after disconnecting a monitor.
- Test mirror mode, HDR, Advanced Color, reconnecting a monitor, sleep, and Explorer restart. Confirm that the app shows the current compatibility status and that the tray icon returns after Explorer restarts.
- On an installed MSIX, test starting in the tray at sign-in, applying a selected sign-in preset, and honoring a startup disable in Windows Settings. Record the Windows build and graphics driver used.

`GammaApp.Core` holds curve generation, presets, shortcut registration logic, serialization, and display recovery. The WinUI project handles desktop integration and native device calls. `GammaApp.Tests` verifies the core behaviors with a simulated display backend.
