# PureTune regression checks

Requirements: Windows, .NET 10 SDK. Run from the repository root.

```powershell
dotnet build CloudLitePlayer/CloudLitePlayer.csproj -c Release
dotnet run --project tests/ProtocolChecks/ProtocolChecks.csproj -c Release
dotnet run --project tests/TaskbarChecks/TaskbarChecks.csproj -c Release
```

`ProtocolChecks` uses an in-memory HTTP handler. It checks all seven NetEase quality levels and PC identity inside the decrypted EAPI envelope, bitrate fallback limits, actual quality reporting, preview/rate-limit/error/cancellation handling, and isolated type=3 QR login sessions. It uses no real account or music service.

`TaskbarChecks` opens and closes a temporary WPF window. It requires an unlocked Windows desktop with DWM enabled. It checks cover replacement and stale completions, native toolbar callbacks and play/pause state, thumbnail dimensions, DWM thumbnail/live-preview submission, minimized updates, and GDI cleanup after 100 submissions. The active DWM thumbnail limit applies even when calling the API directly, so the native submission fixture uses 64px; rendering dimensions are checked independently at 160px. WPF rendering resources are allowed to finalize before measuring GDI counts.

The checks do not establish real-account login success, entitlement to a requested quality, or visual acceptance of the Explorer hover preview. For a final visual check, play a track, hover PureTune in the Windows taskbar, confirm the cover above the previous/play-pause/next buttons, minimize the main window, and repeat the controls while the thumbnail stays open.
