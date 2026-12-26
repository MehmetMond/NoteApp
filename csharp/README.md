# NotizenWinUI – Native C# 1:1-Portierung (WinUI 3 + Win2D)

Vollständige native Windows-1:1-Portierung von **Notizen v1.6.4** auf `.NET 8`, **WinUI 3**, **Win2D / Direct2D** und **Windows.Data.Pdf** – entwickelt für maximale 120-Hz-Stift-Flüssigkeit und minimalen Akkuverbrauch auf dem **Surface Pro 11 (ARM64, 200 % DPI, Surface Pen)**.

## Starten auf dem Surface Pro 11 (ohne Installation)
1. Im GitHub Pre-Release **`NotizenWinUI-win-arm64.zip`** (oder **`NotizenWinUI-win-x64.zip`** für x64-PCs) herunterladen und entpacken.
2. **`NotizenWinUI.exe`** starten (`.NET 8`, `Windows App SDK` und `Win2D` sind vollständig self-contained enthalten).
3. **Notizen aus der Electron-App übernehmen:** In der Electron-App auf der Startseite **Sichern** (`.notizen`-Datei) → in `NotizenWinUI` auf **Wiederherstellen** tippen. Alle Bücher, Seiten, Striche, Formen, Graphen, Tapes, Texte, Notiz-Karten, Bilder und eigene Formen werden 1:1 importiert. Die lokalen Daten liegen getrennt unter `%LOCALAPPDATA%\NotizenWinUI\` (berühren `%APPDATA%\Notizen` nicht).

## Behobene Fehler & Architektur-Highlights (v1.0)
- **Fix für schwarzen Hintergrund & verschwindende Striche (Surface Pro 11):** Umstellung auf ein einziges opakes DirectX-`CanvasSwapChainPanel` (`CanvasAlphaMode.Ignore`) mit Viewport-`_sceneCache` statt gestapelter transparenter SwapChain über `CanvasControl`. Garantiert exakte Papier-/Tischfarben, atomaren Strich-Commit ohne Flackern und **0 % GPU/CPU im Leerlauf**.
- **Volle 1:1-Parität zu v1.6.4:**
  - **Startseite & Bücherregal:** 9 Einbandfarben, 3D-Buch-Animation (respektiert „Animationen reduzieren“), Seiten-Vorschauen, Bücher/Seiten verwalten, `.notizen` v3 Sichern & Wiederherstellen (abwärtskompatibel zu v1/v2/v3).
  - **Seitenformate & Cornell:** Unendlich, DIN A4 & DIN A3 (hoch/quer, zwei Felder bei A3 quer), **Cornell-Vorlage** inkl. Direct2D-`GaussianBlurEffect` zum Verdecken/Aufdecken (PDF-Export immer scharf).
  - **Stift, Textmarker & Washi-Tape:** Druckempfindliche Tinte (120–240 Hz `GetIntermediatePoints`), 1€-Glättung (5 Presets + `ℓℓℓℓ`-Vorschau), Deckkraft, eigener HSV-Farbwähler, Schwebepunkt, Radierer-Ende & Stifttaste-Lasso; flacher Multi-Layer-Textmarker ohne Abdunkeln (Multiply-Blending unter der Schrift) + Halten für gerade Linien; Washi-Tape mit allen **7 Mustern** (inkl. Kätzchen, Hündchen, Teufelchen), Tape-Blase und `on`-Anheftung.
  - **Formen, Graphen, Eigene Formen & Rich Text:** Alle 8 Grundformen mit Excalidraw-Stilen (gestrichelt/gepunktet, abgerundet, von Hand/skizzenhaft, Schraffur/Kreuz/Füllung), Pfeile biegen, Einzel-Breite/Höhe-Griffe, `#shapePop`, 2D/2D+/3D-Koordinatensysteme mit Vektor-Normschrift & „Graph ändern“, eigene Formen-Bibliothek, Rich Text (6 Schriften) und Raster-Snap (`G`).
  - **Notiz-Karten, Bilder & PDF:** Notiz-Karten (`i`-Markierung) mit Mehrfachbildern, Glance-Vollbild und zoombarer Schreibfläche (bis 800 %); Bild-Einfügen (Zwischenablage, Datei, Drag & Drop, Gedrückthalten); mehrseitiger PDF-Import über `Windows.Data.Pdf` (bei DIN A3 quer links, rechts frei für Notizen); PNG- & mehrseitiger PDF-1.4-Export (immer hell); Darkmode, Vollbild (`F11`) und umschaltbares Performance-HUD.

## Lokal bauen & testen
```powershell
# Automatisierte Win2D-Pixel-, Engine- & Backup-v3-Tests (23 Tests)
dotnet build csharp/NotizenWinUI.Tests/NotizenWinUI.Tests.csproj -c Release -r win-x64 -p:Platform=x64
.\csharp\NotizenWinUI.Tests\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\NotizenWinUI.Tests.exe

# ARM64 (Surface Pro 11)
dotnet publish csharp/NotizenWinUI/NotizenWinUI.csproj -c Release -r win-arm64 -p:Platform=ARM64 --self-contained true

# x64 (Standard-Windows-PC)
dotnet publish csharp/NotizenWinUI/NotizenWinUI.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true
```
Siehe [PARITY_CHECKLIST.md](PARITY_CHECKLIST.md) für den vollständigen 1:1-Prüfbericht.
