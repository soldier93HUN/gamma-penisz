# Gamma Penisz workspace

Gamma Penisz is a Windows 11 WinUI 3 desktop utility for per-monitor SDR brightness, contrast, and gamma. Build the x64 MSIX application and run the core tests using the commands in README.md.

- Keep Win32 interop in the app project. Keep color math, monitor ownership, preset selection, and persistence testable with no desktop session.
- Route every display write through the color controller. Re-resolve monitor identity, validate SDR mode, capture the current calibration, and verify readback. Never infer compatibility from the return value of SetDeviceGammaRamp alone.
- Treat monitor device paths as opaque case-insensitive identifiers. Require explicit reassignment when a path changes. Protect calibration written by Windows or another app.
- Keep hotkeys, startup registration, and startup preset application opt-in. Test physical ramp changes only on an interactive Windows desktop with a visible rollback path.
- Add unit coverage for changes to ramp math, ownership or recovery, preset ordering, and persistence. Record the Windows build, monitor topology, and graphics driver when reporting hardware verification.
