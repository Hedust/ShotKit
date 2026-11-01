# Project profile (used by the triage router — edit freely)

- **Type:** desktop app (Windows tray utility)
- **Stack:** C# / WPF, built for `net8.0-windows` with `RollForward=LatestMajor` (runs on the newest installed .NET, e.g. 10), Windows.Media.Ocr via raw WinRT interop (no SDK projection, keeps exe < 1 MB)
- **Phase:** prototype → working v1 base (tray app, overlay, thumbnail, editor, OCR redaction, pin, beauty)
- **Existing conventions:** approved gstack office-hours design doc at `~/.gstack/projects/Screenshot/Hedsut-unknown-design-20261030-051624.md`; wireframe in `docs/wireframe/`
- **Testing:** logic-only — the detection pipeline (rules, PII detectors, entropy, line joining, coverage scoring) is worth testing; UI/capture is verified by hand
- **Run / UI:** no browser UI; `dotnet run --project src/ShotKit` (tray app); release: see README publish command → `dist/ShotKit.exe`; `--selftest <dir>` / `--render-ui <dir>` for checks
- **Preferred frameworks:** gstack (office-hours done)
- **Notes:** never auto-save to OneDrive or other synced folders (user decision); secrets get solid boxes, never blur
