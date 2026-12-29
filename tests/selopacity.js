// Deckkraft-Popup für ausgewählte Inhalte (#sAlpha / #alphaMenu):
// Stift-Strich, Textmarker, Form (Rechteck), getippter Text (it.op, nicht it.al!), Tape, Bild.
// Schnellwahl, Schieberegler (gebündelt als 1 Undo-Schritt), Standard-Reset, Gemischte Auswahl,
// Kollisionsvermeidung mit #shapePop, Darkmode, Export (renderTo) und Neuladen.
// node tests/selopacity.js [Notizen.html]
const { chromium } = require('playwright');
const path = require('path'), DIR = path.resolve(__dirname, '..');
const FILE = path.resolve(process.argv[2] || path.join(DIR, 'Notizen.html'));
const res = {}, fails = [];
const check = (name, ok, info) => { res[name] = info === undefined ? !!ok : info; if (!ok) fails.push(name + (info === undefined ? '' : ' ' + JSON.stringify(info))); };
const near = (a, b, e = 0.01) => Math.abs(a - b) <= e;

(async () => {
  const b = await chromium.launch();
  const ctx = await b.newContext({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 2 });
  const p = await ctx.newPage(), errs = [];
  p.on('pageerror', e => errs.push('pageerror: ' + e.message));
  p.on('console', m => { if (m.type() === 'error') errs.push('console: ' + m.text()); });

  await p.goto('file://' + FILE); await p.waitForTimeout(400);
  await p.evaluate(() => localStorage.clear()); await p.reload(); await p.waitForTimeout(400);
  await p.evaluate(async () => {
    const now = Date.now(), n = { id: uid(), name: 'Deckkraft-Auswahl', created: now, updated: now, thumb: null, bg: 'blank', view: { tx: 0, ty: 0, z: 1 } };
    await dbIndexPut(n); await openNote(n);
  });
  await p.waitForTimeout(400);

  const frames = () => p.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))));
  const cdp = await ctx.newCDPSession(p);
  const pen = (type, x, y) => cdp.send('Input.dispatchMouseEvent', { type, x, y, button: 'left', buttons: type === 'mouseReleased' ? 0 : 1, clickCount: 1, pointerType: 'pen', force: 0.7 });
  async function drag(x0, y0, x1, y1, n = 10) {
    await cdp.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: x0, y: y0, pointerType: 'pen' });
    await pen('mousePressed', x0, y0);
    for (let i = 1; i <= n; i++) await pen('mouseMoved', x0 + (x1 - x0) * i / n, y0 + (y1 - y0) * i / n);
    await pen('mouseReleased', x1, y1); await frames();
  }
  const tap = async (x, y) => {
    await cdp.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y, pointerType: 'pen' });
    await pen('mousePressed', x, y); await pen('mouseReleased', x, y); await frames();
  };
  const px = (x, y) => p.evaluate(([x, y]) => {
    const d = cvMain.getContext('2d').getImageData(Math.round((x + PADC) * DPR), Math.round((y + PADC) * DPR), 1, 1).data;
    return Math.round((d[0] + d[1] + d[2]) / 3);
  }, [x, y]);
  const minPxInRect = (x0, y0, x1, y1) => p.evaluate(([x0, y0, x1, y1]) => {
    const d = cvMain.getContext('2d').getImageData(Math.round((x0 + PADC) * DPR), Math.round((y0 + PADC) * DPR), Math.round((x1 - x0) * DPR), Math.round((y1 - y0) * DPR)).data;
    let m = 255;
    for (let i = 0; i < d.length; i += 4) { const g = (d[i] + d[i + 1] + d[i + 2]) / 3; if (g < m) m = g; }
    return Math.round(m);
  }, [x0, y0, x1, y1]);
  const setRange = v => p.evaluate(v => { const r = $('#alRange'); r.value = v; r.dispatchEvent(new Event('input', { bubbles: true })); }, v);
  const popInfo = () => p.evaluate(() => {
    const m = $('#alphaMenu'), open = isOpen(m), r = m.getBoundingClientRect();
    const sb = $('#selbar'), sp = $('#shapePop');
    const spVis = !sp.classList.contains('hidden'), sr = sp.getBoundingClientRect();
    let sel = null;
    if (S.sel) { const [x0, y0] = toScreen(S.sel.bb[0], S.sel.bb[1]), [x1, y1] = toScreen(S.sel.bb[2], S.sel.bb[3]); sel = [x0, y0, x1, y1].map(Math.round); }
    const hits = (a, b) => a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;
    return {
      open,
      btnVis: !$('#sAlpha').classList.contains('hidden'),
      btnOn: $('#sAlpha').classList.contains('on'),
      val: $('#alVal').textContent,
      range: +$('#alRange').value,
      resetDisabled: $('#alReset').disabled,
      chipsOn: [...$$('#alPresets button.on')].map(b => +b.dataset.v),
      box: [r.left, r.top, r.right, r.bottom].map(Math.round),
      sel,
      overlapsSel: open && !!sel && r.left < sel[2] && r.right > sel[0] && r.top < sel[3] && r.bottom > sel[1],
      overlapsShapePop: open && spVis && hits(r, sr),
    };
  });

  // --- Elemente anlegen ---
  // 1) Stift-Strich (dick, schwarz)
  await p.evaluate(() => { setTool('pen'); S.color.pen = 'ink'; S.alpha.pen = 1; setSize('pen', 4); });
  await drag(200, 220, 480, 220);
  const penId = await p.evaluate(() => S.items.at(-1).id);

  // 2) Textmarker-Strich (Standard 42 %)
  await p.evaluate(() => { setTool('hl'); S.color.hl = '#fdd835'; S.alpha.hl = ALPHA_DEFAULT.hl; setSize('hl', 2); });
  await drag(200, 320, 480, 320);
  const hlId = await p.evaluate(() => S.items.at(-1).id);

  // 3) Rechteck (gefüllt)
  await p.evaluate(() => { setTool('shape'); setShape('rect'); S.shapeStyle = { ds: 'solid', rnd: 0, sl: 0, fs: 'solid' }; S.color.pen = 'ink'; S.alpha.pen = 1; setSize('pen', 3); });
  await drag(200, 420, 380, 520);
  const rectId = await p.evaluate(() => S.items.at(-1).id);

  // 4) Getippter Text (zentriert, damit wir prüfen können dass it.al = 'c' unberührt bleibt!)
  const txId = await p.evaluate(() => {
    const it = { t: 'x', id: uid(), x: 200, y: 600, w: 260, ff: 'sans', fs: 42, c: 'ink', al: 'c', runs: [{ s: 'Hallo', b: 1 }] };
    it.h = textLayout(it).h;
    commit(appendItems(S.items, [it]));
    return it.id;
  });
  await frames();

  // 5) Tape
  await p.evaluate(() => { setTool('tape'); setSize('tape', 2); });
  await drag(700, 220, 860, 220);
  const tapeId = await p.evaluate(() => S.items.at(-1).id);

  // 6) Bild (ein kleines PNG-Canvas in den Store legen)
  const imgItemId = await p.evaluate(async () => {
    const c = document.createElement('canvas'); c.width = c.height = 40;
    const g = c.getContext('2d'); g.fillStyle = '#3576d4'; g.fillRect(0, 0, 40, 40);
    const blob = await canvasToBlob(c, 'image/png'), low = await makeLow(c, 'image/png');
    const imgId = uid(); await dbImagePut({ id: imgId, n: S.note.id, blob, low, w: 40, h: 40 });
    const it = { t: 'i', id: uid(), img: imgId, x: 700, y: 320, w: 80, h: 80 };
    commit(withImages(S.items, [it]));
    return it.id;
  });
  await frames();

  // --- Test 1: Lasso auf Stift-Strich, Popup öffnen ---
  await p.evaluate(() => setTool('lasso'));
  const penPxBefore = await px(340, 220);
  await tap(340, 220);
  await p.click('#sAlpha'); await p.waitForTimeout(250);
  res.penOpen = await popInfo();
  check('Stift-Strich: #sAlpha sichtbar, #alphaMenu offen neben Auswahl, 100 %, Standard deaktiviert',
    res.penOpen.open && res.penOpen.btnVis && res.penOpen.btnOn && res.penOpen.val === '100 %'
    && res.penOpen.range === 100 && res.penOpen.resetDisabled && !res.penOpen.overlapsSel
    && res.penOpen.chipsOn.join() === '100', res.penOpen);

  // --- Test 2: Preset 50 % ---
  const undo0 = await p.evaluate(() => S.undo.length);
  await p.click('#alPresets button[data-v="50"]'); await frames();
  const penPx50 = await px(340, 220);
  res.pen50 = { pxBefore: penPxBefore, px50: penPx50, al: await p.evaluate(id => S.items.find(i => i.id === id).al, penId), pop: await popInfo() };
  check('Preset 50 %: Strich al=0.5, Pixel deutlich heller, Reset aktiv',
    res.pen50.al === 0.5 && penPxBefore < 60 && penPx50 > 110 && penPx50 < 175
    && res.pen50.pop.val === '50 %' && !res.pen50.pop.resetDisabled && res.pen50.pop.chipsOn.join() === '50', res.pen50);

  // --- Test 3: Schieberegler mehrfach ziehen -> nur 1 Undo-Schritt ---
  await setRange(70); await frames();
  await setRange(40); await frames();
  await setRange(30); await frames();
  const penPx30 = await px(340, 220);
  const undoAfter = await p.evaluate(() => S.undo.length);
  res.slider = { px30: penPx30, al: await p.evaluate(id => S.items.find(i => i.id === id).al, penId), undoDelta: undoAfter - undo0 };
  check('Schieberegler mehrfach gezogen (70→40→30 %): al=0.3, heller, genau 1 Undo-Schritt',
    res.slider.al === 0.3 && penPx30 > penPx50 + 25 && res.slider.undoDelta === 1, res.slider);

  // --- Test 4: Esc schließt Popup, Auswahl bleibt, Ctrl+Z macht alles in 1 Schritt rückgängig ---
  await p.keyboard.press('Escape'); await p.waitForTimeout(200);
  res.afterEsc = await popInfo();
  check('Esc schließt #alphaMenu, #sAlpha nicht mehr .on, Auswahl bleibt',
    !res.afterEsc.open && !res.afterEsc.btnOn && !!res.afterEsc.sel, res.afterEsc);
  await p.keyboard.press('Control+z'); await frames();
  const penPxUndo = await px(340, 220);
  res.afterUndo = { al: await p.evaluate(id => S.items.find(i => i.id === id).al, penId), pxBefore: penPxBefore, pxUndo: penPxUndo };
  check('Ctrl+Z: gesamte Deckkraft-Sitzung in 1 Schritt rückgängig (al=undefined, wieder dunkel)',
    res.afterUndo.al === undefined && penPxUndo < 60, res.afterUndo);

  // --- Test 5: Getippter Text (it.op, it.al bleibt 'c'!) ---
  await p.evaluate(id => setSel(new Set([id])), txId); await frames();
  const txPxBefore = await minPxInRect(250, 600, 410, 660);
  await p.click('#sAlpha'); await p.waitForTimeout(250);
  await setRange(40); await frames();
  const txPx40 = await minPxInRect(250, 600, 410, 660);
  res.text = {
    pxBefore: txPxBefore,
    px40: txPx40,
    it: await p.evaluate(id => { const t = S.items.find(i => i.id === id); return { al: t.al, op: t.op }; }, txId),
  };
  check('Text: op=0.4, Ausrichtung al="c" unberührt, Pixel deutlich heller',
    res.text.it.op === 0.4 && res.text.it.al === 'c' && txPxBefore < 60 && txPx40 > 120 && txPx40 < 190, res.text);
  await p.keyboard.press('Escape'); await p.waitForTimeout(200);

  // Im Text-Editor bleibt opacity erhalten und beim Speichern bleibt op/al erhalten
  await p.evaluate(id => { const it = S.items.find(i => i.id === id); openTextEd(it, null, null); }, txId);
  const edOp = await p.evaluate(() => ({ styleOp: $('#txEd').style.opacity, edOp: txEd.op }));
  await p.click('#txOk'); await frames();
  const txAfterEd = await p.evaluate(id => { const t = S.items.find(i => i.id === id); return { al: t.al, op: t.op }; }, txId);
  check('Text-Editor: opacity 0.4 angezeigt und beim Speichern behalten',
    edOp.styleOp === '0.4' && edOp.edOp === 0.4 && txAfterEd.op === 0.4 && txAfterEd.al === 'c', { edOp, txAfterEd });

  // --- Test 6: Gemischte Auswahl (Stift 100 % + Textmarker 42 % + Text 40 %) ---
  await p.evaluate(([a, b, c]) => setSel(new Set([a, b, c])), [penId, hlId, txId]); await frames();
  await p.click('#sAlpha'); await p.waitForTimeout(250);
  res.mixed = await popInfo();
  check('Gemischte Auswahl: zeigt „Gemischt“', res.mixed.open && res.mixed.val === 'Gemischt', res.mixed);
  await p.click('#alPresets button[data-v="50"]'); await frames();
  res.mixed50 = await p.evaluate(([a, b, c]) => {
    const g = id => S.items.find(i => i.id === id);
    return { pen: g(a).al, hl: g(b).al, txOp: g(c).op, txAl: g(c).al };
  }, [penId, hlId, txId]);
  check('Gemischte Auswahl auf 50 %: alle drei gesetzt, tx.al bleibt "c"',
    res.mixed50.pen === 0.5 && res.mixed50.hl === 0.5 && res.mixed50.txOp === 0.5 && res.mixed50.txAl === 'c', res.mixed50);
  await p.click('#alReset'); await frames();
  res.mixedReset = await p.evaluate(([a, b, c]) => {
    const g = id => S.items.find(i => i.id === id);
    return { pen: g(a).al, hl: g(b).al, txOp: g(c).op, txAl: g(c).al, disabled: $('#alReset').disabled };
  }, [penId, hlId, txId]);
  check('Standard-Knopf setzt alle drei zurück (ohne al/op), Reset danach deaktiviert',
    res.mixedReset.pen === undefined && res.mixedReset.hl === undefined && res.mixedReset.txOp === undefined
    && res.mixedReset.txAl === 'c' && res.mixedReset.disabled, res.mixedReset);
  await p.keyboard.press('Escape'); await p.waitForTimeout(200);

  // --- Test 7: Rechteck mit #shapePop (keine Überlappung) ---
  await p.evaluate(() => setTool('lasso'));
  await p.evaluate(id => setSel(new Set([id])), rectId); await frames();
  const rectFillBefore = await px(290, 470);
  await p.click('#sAlpha'); await p.waitForTimeout(250);
  await setRange(25); await frames();
  const rectFill25 = await px(290, 470);
  res.rectPop = await popInfo();
  check('Rechteck mit #shapePop: #alphaMenu überlappt weder Auswahl noch #shapePop, Füllung heller',
    res.rectPop.open && !res.rectPop.overlapsSel && !res.rectPop.overlapsShapePop && rectFill25 > rectFillBefore + 15,
    { pop: res.rectPop, rectFillBefore, rectFill25 });
  await p.keyboard.press('Escape'); await p.waitForTimeout(200);

  // --- Test 8: Nur Tape / nur Bild -> #sAlpha versteckt ---
  await p.evaluate(id => setSel(new Set([id])), tapeId); await frames();
  const tapeBtn = await p.evaluate(() => !$('#sAlpha').classList.contains('hidden'));
  await p.evaluate(id => setSel(new Set([id])), imgItemId); await frames();
  const imgBtn = await p.evaluate(() => !$('#sAlpha').classList.contains('hidden'));
  check('Nur Tape / nur Bild: #sAlpha versteckt', !tapeBtn && !imgBtn, { tapeBtn, imgBtn });

  // --- Test 9: Export (renderTo) und Reload behalten Deckkraft ---
  await p.evaluate(id => setSel(new Set([id])), txId); await frames();
  await p.click('#sAlpha'); await p.waitForTimeout(200);
  await p.click('#alPresets button[data-v="50"]'); await frames();
  await p.keyboard.press('Escape');
  res.exportMinPx = await p.evaluate(async id => {
    const it = S.items.find(i => i.id === id);
    const c = await renderTo([it], [190, 590, 470, 670], 1, 'blank', { light: true });
    const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data;
    let m = 255; for (let i = 0; i < d.length; i += 4) { const g = (d[i] + d[i + 1] + d[i + 2]) / 3; if (g < m) m = g; }
    return Math.round(m);
  }, txId);
  check('Export (renderTo): Text mit 50 % Deckkraft gezeichnet', res.exportMinPx > 110 && res.exportMinPx < 175, res.exportMinPx);

  // Darkmode: Popup weiter lesbar/sichtbar
  await p.evaluate(() => { S.dark = true; applyDark(); });
  await p.click('#sAlpha'); await p.waitForTimeout(200);
  check('Darkmode: #alphaMenu öffnet ohne Fehler', (await popInfo()).open);
  await p.keyboard.press('Escape');

  await p.waitForTimeout(2200);
  await p.reload(); await p.waitForTimeout(600);
  res.reload = await p.evaluate(async ([rId, tId]) => {
    const all = await dbIndexAll(); await openNote(all[0]);
    const r = S.items.find(i => i.id === rId), t = S.items.find(i => i.id === tId);
    return { rectAl: r && r.al, txOp: t && t.op, txAl: t && t.al };
  }, [rectId, txId]);
  check('Nach Neuladen: Rechteck al=0.25, Text op=0.5, tx.al="c"',
    res.reload.rectAl === 0.25 && res.reload.txOp === 0.5 && res.reload.txAl === 'c', res.reload);

  check('Keine Fehler', !errs.length, errs);
  res.fails = fails; res.errs = errs;
  console.log(JSON.stringify(res, null, 1));
  await b.close();
  process.exit(fails.length ? 1 : 0);
})().catch(e => { console.error('FAIL', e); process.exit(1); });
