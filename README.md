# Gamma Penisz

Gamma Penisz is a single-executable Windows 11 desktop utility for adjusting per-monitor SDR brightness, contrast, gamma, and GPU digital vibrance/saturation. Compiled with C# .NET 10 Native AOT and a zero-DLL statically linked Edge WebView2 studio interface, the entire portable app ships as a single ~1.5–3 MB `GammaPenisz.exe` with no external runtime dependencies or sidecar files.

## Download & Portable Use

Run `GammaPenisz.exe` from any folder on Windows 11 x64 (Microsoft Edge WebView2 Runtime is preinstalled on Windows 11). Settings and crash-recovery records are stored in `%LocalAppData%\GammaPenisz` so no extra files or folders are created next to the executable.

## Features & Workflow

1. **Displays**: Select a monitor on the spatial arrangement stage or click **Identify** to show numbered badges on each physical screen.
2. **Channels & Precision Controls**: Adjust **All Channels** together or switch to **Red**, **Green**, or **Blue** independently, plus hardware **Digital Vibrance (%)**. Changes preview live with a real-time LUT transfer curve scope. If the graphics driver rejects an extreme gamma value, Gamma Penisz automatically finds and retains the nearest verified value.
3. **15-Second Safety Rollback**: Click **Apply** to commit a live preview, or press **Revert** / `Esc` (or wait 15 seconds without edits) to restore the previously applied calibration.
4. **Presets & Global Shortcuts**: Click **Save Preset** on **Displays** or **New Preset** on **Presets** to capture multi-monitor adjustments (including live previews). Record or manually assign global hotkeys (`Ctrl` / `Alt` / `Shift` + `A–Z`, `0–9`, or `F1–F11`) per preset, for **Default settings**, or for **Cycle next preset** in **Settings**.
5. **Low-Memory System Tray**: Closing (`X`) hides the window to the system tray and releases the WebView2 UI instance (~4 MB background RAM) while global hotkeys and the tray menu remain active.
6. **Calibration Integrity**: Original hardware gamma ramps and GPU digital vibrance are captured before changes, verified on readback, preserved if Windows or another color tool modifies them externally, and restored automatically when choosing **Restore Original Color**, **Default settings**, or **Quit**.

## Build, Test, and Publish

Requires Windows 11 x64, .NET 10 SDK (`10.0.201` or newer), and Visual Studio C++ Build Tools + Windows 10/11 SDK (`link.exe`) for Native AOT compilation.

```powershell
dotnet build GammaApp.sln -p:Platform=x64
dotnet test tests/GammaApp.Tests/GammaApp.Tests.csproj
```

Publish the standalone Native AOT single-file executable:

```powershell
dotnet publish src/GammaApp/GammaApp.csproj -c Release -r win-x64 -p:Platform=x64 -o artifacts/single-exe
```

This produces a standalone `artifacts/single-exe/GammaPenisz.exe` with the icon, WebView2 static loader, and studio UI embedded inside the binary.

For isolated local preview testing (stores data in `PreviewData` next to the executable and disables Windows startup registry changes):

```powershell
dotnet publish src/GammaApp/GammaApp.csproj -c Release -r win-x64 -p:Platform=x64 -p:GammaAppLocalPreview=true -o artifacts/preview
```

## Display Compatibility

Brightness, contrast, and gamma compose a 16-bit 256-sample per-channel transfer curve over the display's captured hardware calibration via Win32 GDI ramps. Digital vibrance (`0–100%`, with `50%` as neutral) uses native GPU saturation controls via NVIDIA NVAPI (`nvapi64.dll`), AMD ADLX (`amdadlx64.dll`), or AMD ADL2 (`atiadlxx.dll`) when supported by the driver.

HDR, active Advanced Color, mirrored outputs, and remote desktop sessions are detected via `QueryDisplayConfig` and locked from incompatible ramp writes. Each preset entry is keyed by the opaque case-insensitive Windows monitor device path, with explicit monitor reassignment supported when hardware paths change.
