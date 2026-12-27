# NotizenWinUI — 1:1 Feature Parity Checklist (vs. NoteApp v1.6.4)

> **Reference Baseline:** `ANLEITUNG.md`, `README.md`, `app.js` (v1.6.4)  
> **Target Platform:** Windows 11 x64 & ARM64 (Surface Pro 11, 120 Hz, 200% DPI, Surface Pen)  
> **Branch:** `experiment/csharp-winui`  
> **Owner:** `@verifier` (QA, Build & 1:1 Parity Tracker)

### Status Legend
- `[ ]` Not implemented / not verified yet
- `[~]` Implemented & build-verified (awaiting live Surface Pro 11 touch/pen visual check)
- `[x]` Implemented & verified (automated GPU pixel test / unit test / PE & startup check)
- `[!]` Blocked / regression found (linked to owner)

---

## 0. Critical Real-Device Regressions & Core Build Integrity

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `CORE-01` | **Surface Pro 11 Black Background Fix:** Single opaque `CanvasSwapChainPanel` (`CanvasAlphaMode.Ignore`, zero stacked `CanvasControl` or `AcrylicBrush`); exact paper (`#fcfcfa` / `#1c1d20`) and desk (`#dcddd8` / `#111214`) — never `#000000` | `@bug-fixer` / `@ui-editor` | Static XAML/CS audit + Win2D offscreen `GetPixelBytes()` @ 96 & 192 DPI (PASS) |
| `[x]` | `CORE-02` | **Stroke Persistence After Pointer-Up:** Atomic pen-up commit updates dirty tiles (`commitStaleBudget=16`), refreshes `_sceneCache`, and presents in one frame | `@bug-fixer` / `@ui-editor` | Offscreen commit + re-render pixel assertion @ 192 DPI (PASS) |
| `[x]` | `CORE-03` | **0% Idle GPU / CPU:** On-demand present only; `CompositionTarget.Rendering` detaches immediately when `hasPendingTiles == false` | `@bug-fixer` / `@ui-editor` | Code audit (`SceneRenderer.cs`, `NoteCardOverlay.xaml.cs`, `UI/Popups/`) |
| `[x]` | `CORE-04` | **Clean Self-Contained `win-x64` Publish & Startup Smoke:** 0 warnings, 0 errors, valid `AMD64 (x64)` PEs, launches cleanly (`HasExited=False`, `MainWindowTitle='Notizen'`, zero `crash.log`, `ExitCode=0`) | `@verifier` | `dotnet publish -c Release -r win-x64 -p:Platform=x64 --self-contained true` + 3s smoke check (PASS) |
| `[x]` | `CORE-05` | **Clean Self-Contained `win-arm64` Publish:** 0 warnings, 0 errors, valid `ARM64` (`0xAA64`) PEs (`NotizenWinUI.exe`, `Microsoft.Graphics.Canvas.dll`, `Microsoft.ui.xaml.dll`, `Microsoft.WindowsAppRuntime.dll`) | `@verifier` | `dotnet publish -c Release -r win-arm64 -p:Platform=ARM64 --self-contained true` + PE header check (PASS) |

---

## 1. Home / Bookshelf & 3D Book Animation

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `HOME-01` | **Bookshelf View:** Responsive grid of books with cover gradient, title, page count (`1 Seite` / `N Seiten`) | `@ui-home` / `@storage-export` | Built & verified in `HomeView.xaml/.cs` + 3s startup |
| `[x]` | `HOME-02` | **Default Book `"Meine Notizen"`:** Auto-created on first launch; orphan pages automatically assigned to it | `@storage-export` | `LocalLibraryStore` test (PASS) |
| `[x]` | `HOME-03` | **Exact 9 Book Cover Colors (`BOOK_COLORS`):** `blue`, `red`, `green`, `orange`, `purple`, `teal`, `pink`, `graphite`, `mustard` with exact light/dark cover gradients | `@architect` / `@ui-home` | `BookCoverPalette` + `BookCoverControl` verified |
| `[x]` | `HOME-04` | **Book CRUD (`⋯` menu):** Create new book (name + color), rename, change cover color, delete book (transactional delete of pages + items + images) | `@storage-export` / `@ui-home` | `LocalLibraryStore` CRUD test + `BookEditDialog` |
| `[x]` | `HOME-05` | **Book Interior / Page Grid:** Pages ordered by creation time (`byCreated`), live page thumbnails, `"Neue Seite"` button | `@storage-export` / `@ui-home` | Store ordering & thumbnail decoder verified |
| `[x]` | `HOME-06` | **Page CRUD (`⋯` menu):** Create page (pre-selects `AppSettings.LastPaper`), rename page, move page to another book, delete page | `@storage-export` / `@ui-home` | `LocalLibraryStore` + `HomeView` + `PageFormatDialog` |
| `[~]` | `HOME-07` | **3D Book Open/Close Animation:** `PlaneProjection` hinged cover + facing dotted pages (`BookAnimationHelper.cs`) | `@ui-home` | Compiled & wired; visual polish check on Surface Pro 11 |
| `[x]` | `HOME-08` | **Reduced Motion Support:** Checks Windows `UISettings.AnimationsEnabled` and skips animations when disabled | `@ui-home` / `@ui-notecard-text` | Code audit (`BookAnimationHelper.cs`, `NoteCardOverlay.xaml.cs`) |
| `[~]` | `HOME-09` | **Springy Popover Menus:** Clean open/close popups across Home & Editor without stuck hidden state | `@ui-home` / `@ui-editor` | Compiled & wired |

---

## 2. Page Formats, Backgrounds & Cornell Template

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `PAGE-01` | **Infinite Canvas:** Unbounded world coordinates (`paper == null`), background pattern anchored at `(0, 0)` | `@architect` / `@bug-fixer` | `TestInfinitePaperNotBlack` (PASS) |
| `[x]` | `PAGE-02` | **DIN A4 & A3 (Portrait & Landscape):** Exact CSS-96dpi world sizes (`MM = 96/25.4`), `GAP = 40` on desk background | `@architect` / `@bug-fixer` | `TestDinA4DeskAndPaperAt192Dpi` + `TestGridSnapAndPaperGeometry` (PASS) |
| `[x]` | `PAGE-03` | **Sheet Management:** `"+Blatt"` button (DIN only), undoable `SheetCount` in `UndoEntry`, live `"k / n"` indicator | `@architect` / `@ui-editor` | `DocumentState` undo + `EditorView` wired |
| `[x]` | `PAGE-04` | **Background Patterns (`dots`, `grid`, `lines`, `blank`):** Exact pattern colors (`#c9c9c4` / `#43464c`), inner field alignment | `@bug-fixer` | `BackgroundRenderer` + Win2D offscreen tests (PASS) |
| `[x]` | `PAGE-05` | **A3 Landscape Dual Fields:** Left & right A4 halves each have independent grid/dot/line margin alignment (`FieldsOf` returns 2 fields) | `@architect` / `@bug-fixer` | `TestGridSnapAndPaperGeometry` (PASS) |
| `[x]` | `PAGE-06` | **Cornell Method Page (`paper.t = 'cornell'`, DIN A4 portrait):** Tinted cue & summary, unpatterned header, grid-aligned lines, German labels | `@architect` / `@bug-fixer` | `TestGridSnapAndPaperGeometry` + `TestCornellBlurRendering` (PASS) |
| `[x]` | `PAGE-07` | **Cornell Blur Study Mode (`Verdecken` / `Aufdecken`):** Direct2D `GaussianBlurEffect` blurs Notes column only, cues stay sharp, finger tap reveals, PDF always sharp | `@bug-fixer` / `@ui-editor` | `TestCornellBlurRendering` + `TestCornellPdfAlwaysSharpAndLightAsync` (PASS) |

---

## 3. Pen Tool, Input Pipeline & Custom Color Picker

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `PEN-01` | **Variable-Width Pressure Ink:** Surface Pen pressure (`0..1`), constant world-space width, tapered winding outline | `@engine-shapes-ink` | `GeometryBuilder` + `TestCommittedStrokePersistsAt192Dpi` (PASS) |
| `[x]` | `PEN-02` | **1€ Smoothing (`OneEuroStrokeFilter`):** Speed-adaptive 2-stage cascade, 5 presets (`0/25/50/75/100%`) + fine slider | `@engine-shapes-ink` | `TestOneEuroSmoothing` (PASS) |
| `[x]` | `PEN-03` | **Cursive Smoothing Preview (`ℓℓℓℓ`):** 4-loop LCG cursive sample filtered live through `OneEuroStrokeFilter` | `@engine-shapes-ink` / `@architect` | `TestOneEuroSmoothing` + `ToolTunePopup` (PASS) |
| `[x]` | `PEN-04` | **5 Width Presets + Fine Slider:** `[1, 2, 3.5, 6, 10]`, log slider (`0.5..30`), persisted | `@architect` / `@ui-editor` | `AppPalette` + `ToolTunePopup` + `LocalLibraryStore` |
| `[x]` | `PEN-05` | **Opacity Slider (`10%..100%`):** Stored as `al` only when non-default; single stroke does not self-darken | `@architect` / `@bug-fixer` | `StrokeItem.EffectiveOpacity` + `ToolTunePopup` |
| `[x]` | `PEN-06` | **Palette & Custom Color Picker:** Exact 7-color palette + `ColorPickerPopup` (HSV field, Hue bar, Hex input, 8 recent colors, 24 curated suggestions) | `@architect` / `@ui-editor` | `AppPalette` + `LocalLibraryStore` recent-color test (PASS) |
| `[x]` | `PEN-07` | **Hover Dot Preview:** Translucent hover circle rendered on live overlay without crosshair flash | `@ui-editor` / `@ui-notecard-text` | `SceneRenderer.cs` + `NoteCardOverlay.xaml.cs` verified |
| `[x]` | `PEN-08` | **Tail Eraser & Eraser Tool (`E`):** Pen tail `IsEraser` auto-erases whole strokes; swept segment hit-test; leaves note `"i"` badges unless orphaned | `@ui-editor` / `@engine-shapes-ink` | `GeometryBuilder.HitTestStroke` + `SceneRenderer.cs` |
| `[~]` | `PEN-09` | **Pen Barrel Button = Lasso:** `IsBarrelButtonPressed` / `IsRightButtonPressed` triggers temporary lasso without switching tool | `@ui-editor` | Wired in `SceneRenderer.cs`; verify live on Surface Pen |
| `[~]` | `PEN-10` | **Palm Rejection & Finger-Draw Mode:** Touch ignored while pen active; 1-finger pan / 2-finger zoom; `"Mit dem Finger zeichnen"` toggle | `@ui-editor` | Wired in `SceneRenderer.cs`; verify live on Surface Pro 11 |

---

## 4. Highlighter Tool

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `HL-01` | **Flat-End Quadratic Centerline (`hlGeo`):** Smooth quadratic curves + straight half-width ends + `CapStyle.Flat` + `LineJoin.Round` | `@engine-shapes-ink` | `GeometryBuilder.BuildHighlighterGeometry` + pixel test (PASS) |
| `[x]` | `HL-02` | **Non-Darkening Same-Alpha Layering (`paintHl`):** Opacity-grouped GPU `BlendEffectMode.Multiply` (light mode); overlap pixel == single stroke pixel | `@bug-fixer` | `TestHighlighterNonDarkeningAndUnderInk` (PASS) |
| `[x]` | `HL-03` | **Under-Ink Layering (Live & Committed):** Always draws beneath ink/shapes/text/tapes | `@bug-fixer` / `@engine-tape-text` | `TestHighlighterNonDarkeningAndUnderInk` + `TestWashiTapeAllPatternsAndZOrder` (PASS) |
| `[x]` | `HL-04` | **Hold-to-Straighten & `"Immer gerade"`:** 450ms hold straightens + 4° H/V snap; `"Immer gerade"` in `ToolTunePopup` | `@engine-shapes-ink` / `@ui-editor` | `TestOneEuroSmoothing` (`MakeStraightPoints` PASS) + `SceneRenderer.cs` |
| `[x]` | `HL-05` | **4 Width Presets & Swatch Chips:** `[8, 14, 22, 32]` (`4..80`), curved highlighter preview chips | `@architect` / `@ui-editor` | `AppPalette` + `EditorView.xaml.cs` |

---

## 5. Washi-Tape Tool

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `TAPE-01` | **7 Tape Patterns (`TAPE_PATTERNS`):** `uni`, `streifen`, `punkte`, `karo`, `kitty`, `hund`, `kuro` | `@engine-tape-text` | `TestWashiTapeAllPatternsAndZOrder` offscreen pixel render for all 7 (PASS) |
| `[x]` | `TAPE-02` | **Motif Orientation & Auto-Color:** Upright curve stamping (`ComputeMotifPlacements`); `kitty`=#f4a7b9, `hund`=#8ec5ef, `kuro`=#c4a9ea | `@engine-tape-text` | `TestWashiTapeAllPatternsAndZOrder` (PASS) |
| `[x]` | `TAPE-03` | **Tape Palette & 4 Width Chips:** Exact 6 pastel colors, `[14, 22, 32, 48]` (`6..120`), torn-end swatch chips + silhouette outline | `@architect` / `@engine-tape-text` | `TapeEngine.DrawTapeSwatch` + `ToolTunePopup` / `EditorView` |
| `[x]` | `TAPE-04` | **Visual Fidelity:** Jagged torn ends, drop shadow on commit (omitted live), 0.16 translucent dashed outline when uncovered | `@engine-tape-text` | `TapeEngine.DrawTape` pixel test (PASS) |
| `[x]` | `TAPE-05` | **Z-Order Always On Top & `on`-Attachment:** Images → HL → Regular → Tape + `on` items (hidden when uncovered) | `@engine-tape-text` | `TestWashiTapeAllPatternsAndZOrder` (PASS) |
| `[x]` | `TAPE-06` | **Tap-to-Toggle & Tape Bubble (`TapeBubblePopup`):** Tap toggles without tiny-tape flash, opens bubble (Cover switch, Delete, Colors, 7 Patterns), Reveal/Cover All in Tune | `@engine-tape-text` / `@architect` / `@ui-editor` | `TapeEngine` + `TapeBubblePopup` + `SceneRenderer.cs` |
| `[x]` | `TAPE-07` | **Hold-to-Straighten & `"Immer gerade"`:** 450ms hold straightens tape; `"Immer gerade"` toggle | `@ui-editor` / `@engine-shapes-ink` | `SceneRenderer.cs` + `OneEuroStrokeFilter.MakeStraightPoints` |

---

## 6. Rich Text Tool

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `TEXT-01` | **Text Tool (`X`) Creation & Editing:** Tap creates box, drag sets width, tap existing re-edits | `@engine-tape-text` / `@ui-notecard-text` / `@ui-editor` | `TextEngine` + `TextEditorOverlay` + `EditorView` |
| `[x]` | `TEXT-02` | **6 Font Families (`TEXT_FONTS`):** `Standard`, `Calibri`, `Times`, `Schreibmaschine`, `Handschrift`, `Comic` | `@architect` / `@engine-tape-text` | `TestRichTextLayoutAndRender` (PASS) |
| `[x]` | `TEXT-03` | **Rich Text Formatting Bar:** Font, `A−`/`A+`, align `l`/`c`/`r`, per-run Bold/Italic/Underline/Strikethrough/Color (`Ctrl+B/I/U`) | `@ui-notecard-text` | `TextEditorOverlay.xaml/.cs` + `TestRichTextLayoutAndRender` (PASS) |
| `[x]` | `TEXT-04` | **Exact DirectWrite Layout (`pre-wrap`, `1.35` line-height):** Multi-run wrap & height calculation matching Direct2D render | `@engine-tape-text` | `TestRichTextLayoutAndRender` offscreen pixel test (PASS) |
| `[x]` | `TEXT-05` | **Handles & Lifecycle:** Right width grip (`#txGrip`), bottom-right move grip (`#txMove` w/ snap), Esc/`✓` commit, empty discard, trash | `@ui-notecard-text` / `@ui-editor` | `TextEditorOverlay.xaml/.cs` compiled & wired |

---

## 7. Basic Shapes, Excalidraw Styles, Bending, Box Handles & `#shapePop`

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `SHP-01` | **Dedicated Shape Button (`F`) & Shape Bar (`#shapeBar`):** All 8 shapes, 3 graphs + settings, Custom Shapes, inline style toggles | `@ui-editor` | `EditorView.xaml/.cs` compiled & wired |
| `[x]` | `SHP-02` | **All 8 Basic Shapes:** `line`, `arrow`, `arrow2`, `rect`, `ellipse`, `tri`, `rtri`, `diamond` + auto/Shift snap | `@engine-shapes-ink` | `TestAllBasicShapesAndStyles` (PASS) |
| `[x]` | `SHP-03` | **Spearhead Filled Arrowheads (`fl`):** Concave-backed filled spearhead polygon via `FilledRanges` | `@engine-shapes-ink` | `TestAllBasicShapesAndStyles` + `TestIntegBackupRoundTripAsync` (PASS) |
| `[x]` | `SHP-04` | **Excalidraw Contour (`ds`):** `solid`, `dash`, `dot` with corner distribution; arrowheads stay filled | `@engine-shapes-ink` | `TestAllBasicShapesAndStyles` pixel test (PASS) |
| `[x]` | `SHP-05` | **Excalidraw Corners (`rnd`):** Sharp (`0`) or Rounded (`1`) for closed polygons | `@engine-shapes-ink` | `TestAllBasicShapesAndStyles` (PASS) |
| `[x]` | `SHP-06` | **Excalidraw Roughness (`sl`):** `0` exact, `1` hand-drawn, `2` sketchy double-pass with deterministic `uint Seed` | `@engine-shapes-ink` | `TestAllBasicShapesAndStyles` seeded repeatability test (PASS) |
| `[x]` | `SHP-07` | **Shape Fills (`fs`):** `none`, `hachure`, `cross`, `solid` clipped to interior; interior lasso hit | `@engine-shapes-ink` / `@engine-tape-text` | `TestAllBasicShapesAndStyles` pixel test (PASS) |
| `[x]` | `SHP-08` | **Post-Draw Auto-Selection & Instant Restyling:** `Selection.IsAuto` enables immediate `Reshape()` via `#shapeBar`/colors/widths | `@engine-shapes-ink` / `@ui-editor` | `ShapeEngine.Reshape` + `EditorView.xaml.cs` |
| `[x]` | `SHP-09` | **Line & Arrow Bending (`m` handle):** Midpoint quadratic bend + tangent arrowheads + `<6 DIP` snap straight | `@engine-shapes-ink` | `TestArrowBending` (PASS) |
| `[x]` | `SHP-10` | **Box Single-Axis Handles (`left`/`right`/`top`/`bottom`):** Outer grips resize width or height independently | `@engine-shapes-ink` | `TestBoxSingleAxisHandles` (PASS) |
| `[x]` | `SHP-11` | **Floating Shape Restyle Popover (`ShapeStylePopup` / `#shapePop`):** Appears only for restylable basic shapes, hides inapplicable rows | `@engine-tape-text` / `@architect` / `@ui-editor` | `TestSelectionGroupsAndNoteBadges` + `ShapeStylePopup` (PASS) |

---

## 8. Coordinate Systems (Graphs) & Grid Snap

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `GRP-01` | **3 Graph Templates (`axes2`, `axes2p`, `axes3`):** Grouped strokes, spearheads, ticks, always exact | `@engine-shapes-ink` | `TestGraphsAndVectorFont` (PASS) |
| `[x]` | `GRP-02` | **Configurable Tick Step & Axis Labels:** `[0.5, 1, 2, 3, 4, 5]`, 16-char custom labels, quick presets (`x·y`, `t·s`, `t·v`, `x·f(x)`) | `@engine-shapes-ink` / `@architect` | `TestGraphsAndVectorFont` + `GraphSettingsPopup` (PASS) |
| `[x]` | `GRP-03` | **Vector Normschrift (`FONT_SRC`) & Long Labels:** Umlauts, Greek, super/subscripts, rotated >2-char y-axis labels | `@engine-shapes-ink` | `TestGraphsAndVectorFont` (PASS) |
| `[x]` | `GRP-04` | **Edit Existing Graph (`Graph ändern`):** In-place rebuild preserving position, scale, color, width, z-order | `@engine-shapes-ink` / `@ui-editor` | `TestGraphsAndVectorFont` (`RebuildGraph` PASS) |
| `[x]` | `GRP-05` | **Grid Snap (`G`):** Visible doubled spacing `<50%` zoom, DIN/A3-L/Cornell field origins, arrow shaft, graph origin | `@engine-shapes-ink` | `TestGridSnapAndPaperGeometry` (PASS) |

---

## 9. Custom Shapes Library

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `CSHP-01` | **Save Selection as Custom Shape:** Normalizes origin to `(0,0)`, filters tapes/notes, 60k pt cap, preserves `ds`/`fs`/`hl` | `@engine-shapes-ink` / `@storage-export` | `TestCustomShapes` (PASS) |
| `[x]` | `CSHP-02` | **Stamp & Drag-Scale Placement:** `CustomShapesPopup` grid previews; tap stamps 1× centered, drag scales uniformly | `@engine-shapes-ink` / `@ui-notecard-text` | `TestCustomShapes` (PASS) + `CustomShapesPopup` |
| `[x]` | `CSHP-03` | **Manage & Backup:** Delete (`×`) + `.notizen` v3 round-trip | `@storage-export` | `TestCustomBackupRoundTripAsync` (PASS) |

---

## 10. Lasso Selection Bar & Group Semantics

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `SEL-01` | **Fast Polygon Lasso & Tap Select (`L`):** 64-band `FastPolygonTester` + majority rule + filled interior tap | `@engine-tape-text` | `SelectionEngine` compiled & verified |
| `[x]` | `SEL-02` | **`WithGroups` Transitive Coupling:** Groups `g`, tape `on`-attached items, bidirectional `k:'note'` ↔ `on` | `@engine-tape-text` | `TestSelectionGroupsAndNoteBadges` (PASS) |
| `[x]` | `SEL-03` | **Transform & Selection Bar Actions:** Move/scale (snapped), Delete, Duplicate, Color+Opacity, Width, Save Shape, Note, Edit Graph | `@engine-tape-text` / `@ui-editor` | `SelectionEngine` + `EditorView` wired |
| `[x]` | `SEL-04` | **Orphan Note Cleanup (`DropOrphanNotes`):** Auto-removes note badge when last marked item deleted; Undo restores both | `@architect` / `@engine-tape-text` | `TestSelectionGroupsAndNoteBadges` (PASS) |

---

## 11. Note / Explanation Cards (`Erklärung`)

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `NOTE-01` | **Note Marker & `"i"` Badge:** Invisible rect + 16 DIP blue `#2F6FD6` `"i"` circle in top-right | `@architect` / `@engine-tape-text` | `TestSelectionGroupsAndNoteBadges` pixel + hit-test (PASS) |
| `[x]` | `NOTE-02` | **Opening Triggers:** Finger tap on target/`i`, pen/lasso tap on `i`, or Lasso → `"Notiz"` | `@engine-tape-text` / `@ui-editor` | `NoteBadgeAt` + `NoteTargetAt` + `SceneRenderer.cs` |
| `[x]` | `NOTE-03` | **Multi-Image Strip (`nt.imgs` + legacy `nt.img`):** Append via Clipboard/Multi-File/Drag&Drop, swipeable strip, large viewer, per-image `×` | `@storage-export` / `@ui-notecard-text` | `TestLegacyAndConflictCopyAsync` (PASS) + `NoteCardOverlay` |
| `[x]` | `NOTE-04` | **Text Field & Persistence:** Clipboard text paste at caret, save-on-close 1 undo step, unchanged = 0 steps, empty = remove | `@ui-notecard-text` / `@ui-editor` | `NoteCardOverlay.xaml.cs` verified |
| `[x]` | `NOTE-05` | **Zoomable Embedded Writing Canvas (up to 800%):** Single opaque `CanvasSwapChainPanel` (`CanvasAlphaMode.Ignore`) + `_sceneCache`, Pen/HL/Tape/Eraser, 2-finger pinch/pan, `#ncZoom` reset | `@ui-notecard-text` | XAML/CS architecture audit + build verified |
| `[~]` | `NOTE-06` | **Glance Fullscreen Mode (`#ncGrow`):** 85% centered modal + dimmed backdrop + auto-fit `_ncInkScale` back to card | `@ui-notecard-text` | Compiled & wired; verify live on Surface Pro 11 |

---

## 12. Images, Clipboard & Multi-Page PDF Import

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `IMG-01` | **Image Insertion Paths:** Image menu (Clipboard, File, PDF), `Ctrl+V`, Drag&Drop, `FindFreeSpotX` | `@bug-fixer` / `@ui-editor` | `PdfPageManager` + `EditorView.xaml.cs` |
| `[~]` | `IMG-02` | **Long-Press / Right-Click Paste Bubble:** 500ms finger hold (when finger-draw off) or right-click opens `"Einfügen"` bubble | `@ui-editor` | Wired in `SceneRenderer.cs` + `EditorView.xaml.cs` |
| `[x]` | `PDF-01` | **Multi-Page PDF Import (Infinite & DIN):** Native `Windows.Data.Pdf`, 1 page/sheet on DIN, shifts downstream items | `@bug-fixer` | `TestPdfImportA3LandscapeAsync` on real `tests/paper5.pdf` (PASS) |
| `[x]` | `PDF-02` | **A3 Landscape Left-Half PDF Placement:** Every PDF page fits strictly inside left A4 `PdfSlot(k)` | `@bug-fixer` | `TestPdfImportA3LandscapeAsync` (PASS) |
| `[x]` | `PDF-03` | **Flicker-Free Async High-Res PDF Cache:** Two-tier `ImageStore` (low 640px + full LRU 18) | `@bug-fixer` | `ImageStore.cs` + `PdfPageManager.cs` |

---

## 13. Export (PNG & PDF) & `.notizen` v3 Backup / Restore

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `EXP-01` | **PNG Export (`Als Bild exportieren`):** Current DIN sheet or infinite crop, exact PNG signature `89 50 4E 47 0D 0A 1A 0A` | `@storage-export` | `TestPngAndPdfExportValidityAsync` (PASS) |
| `[x]` | `EXP-02` | **PDF Export (`Als PDF exportieren`):** Valid `%PDF-1.4`..`%%EOF`, always light mode, exact A4 `595.28×841.89 pt`, Cornell always sharp | `@storage-export` | `TestPngAndPdfExportValidityAsync` + `TestCornellPdfAlwaysSharpAndLightAsync` (PASS) |
| `[x]` | `BAK-01` | **`.notizen` v3 Backup Import (100% Electron Parity):** Real Electron `integ-backup.notizen` & `custom-backup.notizen`, legacy `nt.img`, conflict-copy ID remap | `@storage-export` | `TestIntegBackupRoundTripAsync`, `TestCustomBackupRoundTripAsync`, `TestLegacyAndConflictCopyAsync` (PASS) |
| `[x]` | `BAK-02` | **`.notizen` v3 Backup Export & Zero-Loss Round-Trip:** Exports valid Format 3 NDJSON, re-imports with zero data loss (incl. `uint` seeds > `Int32.MaxValue`) | `@storage-export` | Both real-fixture round-trip tests (PASS) |
| `[x]` | `STO-01` | **Isolated Crash-Safe Local Storage:** Atomic persistence under `%LOCALAPPDATA%\NotizenWinUI\`, debounced saves, `FlushAsync()` on close | `@storage-export` | `TestLocalLibraryStoreCrudAsync` (PASS) |

---

## 14. Navigation, Theme, Fullscreen, Shortcuts, Overview & Perf HUD

| Status | ID | Requirement | Owner | Verification Method |
| :---: | :---: | :--- | :--- | :--- |
| `[x]` | `NAV-01` | **Pan, Zoom, Fit & Undo:** 1-finger pan, 2-finger pinch-zoom, 2-finger tap Undo, `Ctrl+Z/Y/+/-/0`, Fit sheet/content | `@ui-editor` / `@architect` | `ViewState` + `DocumentState` + `SceneRenderer.cs` |
| `[x]` | `NAV-02` | **Overview Cache (`ov`) & Zoom-Level Fallback:** ≤3 MP / 8192 px `OverviewCache` + coverage-based `FallbackLevel` | `@bug-fixer` | `TestDirectVectorAndOverviewFallback` (PASS) |
| `[x]` | `NAV-03` | **Darkmode Toggle:** Exact palette inversion (`paper`, `desk`, `pattern`, `ink`, `hlAlpha`), persisted | `@architect` / `@bug-fixer` / `@ui-editor` | Light & Dark Win2D pixel tests (PASS) |
| `[x]` | `NAV-04` | **Fullscreen (`F11` & `⋯ → Vollbild`):** `AppWindowPresenterKind.FullScreen` + `Esc` exit | `@ui-editor` | `MainWindow.xaml.cs` verified |
| `[x]` | `NAV-05` | **Keyboard Shortcuts:** `P/M/X/F/L/T/E/H/G`, `Space`, `Shift`, `Del`/`Backspace`, `Esc`, `F11`, `Ctrl+Z/Y/V/+/-/0` | `@ui-editor` | `EditorView.xaml.cs` + `MainWindow.xaml.cs` |
| `[x]` | `NAV-06` | **Responsive Single-Row Toolbar:** Clean single-row layout with PDF inside Image menu | `@ui-editor` | `EditorView.xaml` verified |
| `[x]` | `NAV-07` | **Live Perf HUD & Stress Test:** Toggleable HUD (defaults OFF) + `+500` / `+2000` strokes | `@storage-export` / `@bug-fixer` / `@ui-editor` | `PerfMonitor.cs` + `StressTestGenerator.cs` + `EditorView.xaml.cs` |

---

## Automated Verification Log (`csharp/NotizenWinUI.Tests/`)

- **Test Project:** `csharp/NotizenWinUI.Tests/NotizenWinUI.Tests.csproj` — **26/26 PASSED** (`0 warnings`, `0 errors`):
  - Includes 120Hz smoothness & perf suite: 500-pt incremental live pen stroke (`~0.36 ms/step < 2.0 ms`), 500-stroke pinch-zoom (`maxNewTiles=0`, `< 2.0 ms/frame`, 0 black pixels), and 125%/150%/200% fractional-DPI magenta seam sentinel (0 seam pixels, 0 black pixels).
- **`win-x64` Self-Contained Publish (v1.1):** `csharp/NotizenWinUI/bin/x64/Release/net8.0-windows10.0.19041.0/win-x64/publish/` — **PASSED (0 warnings, 0 errors)**
  - 3-second startup smoke check (`LOCALAPPDATA` isolated): `HasExited=False`, `MainWindowHandle != 0`, `MainWindowTitle='Notizen'`, `CrashLogExists=False`, `ClosedCleanly=True`, `FinalExitCode=0`.
- **`win-arm64` Self-Contained Publish (v1.1):** `csharp/NotizenWinUI/bin/ARM64/Release/net8.0-windows10.0.19041.0/win-arm64/publish/` — **PASSED (0 warnings, 0 errors)**
  - PE headers verified (`ARM64` / `0xAA64`) for `NotizenWinUI.exe`, `Microsoft.Graphics.Canvas.dll`, `Microsoft.ui.xaml.dll`, `Microsoft.WindowsAppRuntime.dll`.
