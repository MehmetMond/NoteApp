# NotizenWinUI – C# Performance-Prototyp (WinUI 3 + Win2D)

Nativer Windows-Prototyp (`.NET 8`, **WinUI 3**, **Win2D / Direct2D**, **Windows.Data.Pdf**) zum direkten Performance- und Akku-Vergleich gegen die Electron-Version (`v1.6.4`) auf dem **Surface Pro 11 (ARM64, 120 Hz, Surface Pen)**.

## Starten auf dem Surface Pro 11 (ohne Installation)
1. Im GitHub Pre-Release die Datei **`NotizenWinUI-win-arm64.zip`** herunterladen.
2. Entpacken und **`NotizenWinUI.exe`** starten (alles enthalten: `.NET 8`, `Windows App SDK` und `Win2D` sind self-contained gebündelt).

## Was du auf dem Surface gut vergleichen kannst
- **Leerlauf / Akku:** Im HUD unten rechts zeigt `Ruhe (0 Hz · 0 % GPU)` an, dass bei Stillstand kein Render-Loop läuft. Im Task-Manager (GPU / Energieverbrauch / RAM) direkt gegen die Electron-App vergleichen.
- **Stift-Latenz (120 Hz + 240 Hz Pointer):** Schnelles Schreiben mit dem Surface Pen nutzt `GetIntermediatePoints` + transparente DirectX-`CanvasSwapChain` (`Present(0)`) ohne XAML-Layout-Umweg. Das Stift-Ende radiert automatisch, die Handballenerkennung (Palm Rejection) sperrt Touch beim Schreiben.
- **Große PDFs:** Über **PDF** (oder `Strg+O`) eine große Vorlesungs-PDF (z. B. 50+ Folien) laden. `Windows.Data.Pdf` rendert Seiten asynchron und bedarfsgesteuert (Vorschau + High-Res-LRU-Cache bis 2400 px), ohne die Oberfläche einzufrieren.
- **Viele Striche (Stress-Test):** Im Menü `⋯` direkt **+500 Striche** oder **+2000 Striche** erzeugen und per 2-Finger-Zoom / Panning testen.
- **Kachel-Cache vs. Direkt-Direct2D:** Unter **Stift → Direct2D Render-Modus** kannst du live zwischen dem 512-px-GPU-Kachel-Cache und reinem Direct2D-Vektor-Rendering umschalten.

## Lokal bauen
```powershell
# ARM64 (Surface Pro 11)
dotnet publish csharp/NotizenWinUI/NotizenWinUI.csproj -c Release -r win-arm64 -p:Platform=ARM64 --self-contained true

# x64 (Standard-Windows-PC)
dotnet publish csharp/NotizenWinUI/NotizenWinUI.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true
```
