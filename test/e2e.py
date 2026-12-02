"""Durchgehender Test: startet trueSIP mit eigenem Datenordner gegen mockpbx. Kein echtes Audiogerät, kein echter Anbieter.
Aufruf: e2e.py <trueSIP.exe> <testordner> <wav 48k mono>"""
import wave, sys, os, subprocess, time, json, shutil, ctypes
import uiautomation as ui, numpy as np
from PIL import Image
from mockpbx import Pbx
exe, tdir, wav = sys.argv[1:4]
import psutil
if any((p.info['name'] or '').lower() in ('leitung.exe', 'truesip.exe') for p in psutil.process_iter(['name'])):   # sonst tippt der Test in die echte Anmeldung
    sys.exit('Leitung/trueSIP läuft noch. Erst ganz beenden, sonst landen Testdaten in den echten Einstellungen.')
data = os.path.join(tdir, 'data'); shots = os.path.join(tdir, 'shots'); shutil.rmtree(data, True); os.makedirs(data); os.makedirs(shots, exist_ok=True)
ui.SetGlobalSearchTimeout(6)
pbx = Pbx('testlogin', 'test-kennwort')
addr = f'127.0.0.1:{pbx.port}'
json.dump({"Accounts": [{"Domain": addr, "Registrar": addr, "Number": "", "AuthName": "", "Stun": ""}], "HideNumbers": "+492211234500"}, open(data + '/settings.json', 'w'))
env = dict(os.environ, LEITUNG_DATA=data, LEITUNG_TEST='1', LEITUNG_WAV=wav)
proc = subprocess.Popen([exe], env=env)
fails = []; checks = 0
def ok(c, name):
    global checks; checks += 1; print(('OK   ' if c else 'FAIL ') + name, flush=True)
    if not c: fails.append(name)
def wait(f, t=6):
    e = time.time() + t
    while time.time() < e:
        try:
            if f(): return True
        except Exception: pass
        time.sleep(.1)
    return False
win = ui.WindowControl(searchDepth=1, Name='trueSIP', ProcessId=proc.pid)
def el(i, root=None): return (root or win).Control(AutomationId=i, searchDepth=14)
def text(i, root=None): return el(i, root).Name
def click(i, root=None): el(i, root).GetPattern(ui.PatternId.InvokePattern).Invoke()
def nav(i): el(i).GetPattern(ui.PatternId.SelectionItemPattern).Select(); time.sleep(.3)
def setv(i, v, root=None): el(i, root).GetPattern(ui.PatternId.ValuePattern).SetValue(v)
def exists(i, root=None): return el(i, root).Exists(.3, .1) and not el(i, root).IsOffscreen
def popup(): return ui.WindowControl(searchDepth=1, Name='Eingehender Anruf', ProcessId=proc.pid)
def journal(): return json.load(open(data + '/journal.json', encoding='utf8'))
def shot(name, w=None):
    w = w or win; h = w.NativeWindowHandle; r = w.BoundingRectangle; W, H = r.width(), r.height()
    u, g = ctypes.windll.user32, ctypes.windll.gdi32
    for f in (u.GetWindowDC, g.CreateCompatibleDC, g.CreateCompatibleBitmap): f.restype = ctypes.c_void_p
    P = ctypes.c_void_p; dc = u.GetWindowDC(P(h)); m = g.CreateCompatibleDC(P(dc)); b = g.CreateCompatibleBitmap(P(dc), W, H); g.SelectObject(P(m), P(b)); u.PrintWindow(P(h), P(m), 2)
    class BI(ctypes.Structure): _fields_ = [('s', ctypes.c_uint32), ('w', ctypes.c_int32), ('h', ctypes.c_int32), ('p', ctypes.c_uint16), ('c', ctypes.c_uint16), ('x', ctypes.c_uint32 * 6)]
    bi = BI(40, W, -H, 1, 32); buf = ctypes.create_string_buffer(W * H * 4); g.GetDIBits(P(m), P(b), 0, H, buf, ctypes.byref(bi), 0)
    Image.frombuffer('RGB', (W, H), buf, 'raw', 'BGRX', 0, 1).save(os.path.join(shots, name + '.png'))
def alaw(b):
    x = np.frombuffer(b, np.uint8) ^ 0x55; s = x & 0x80; e = (x >> 4) & 7; m = x & 15
    v = np.where(e == 0, (m.astype(int) << 4) + 8, ((m.astype(int) << 4) + 0x108) << np.maximum(e.astype(int) - 1, 0)); return np.where(s, v, -v)
try:
    ok(win.Exists(15), 'Fenster startet'); assert win.ProcessId == proc.pid, 'fremdes trueSIP-Fenster'; time.sleep(1)
    shot('01_einrichten')
    # Anmeldung
    setv('SNumber', '0221 9876543'); setv('SAuth', 'testlogin'); setv('SPass', 'falsch-test'); click('SSave')
    ok(wait(lambda: 'abgelehnt' in text('Status'), 10), 'falsches Kennwort wird gemeldet')
    setv('SPass', 'test-kennwort'); click('SSave')
    ok(wait(lambda: text('Status') == '02219876543', 10), 'Anmeldung klappt: ' + text('Status'))
    ok('test-kennwort' not in open(data + '/settings.json').read(), 'Kennwort liegt nicht im Klartext auf der Platte')
    # Abgehend, G.722
    nav('NavDial'); setv('DialBox', '+49 (0)30 1234-567'); shot('02_waehlen'); click('CallBtn')
    ok(wait(lambda: pbx.out and pbx.out[-1].up), 'abgehender Anruf verbunden')
    d = pbx.out[-1]; ok(d.ruri == f'sip:+49301234567@{addr}', 'gewählte Nummer bereinigt: ' + d.ruri); ok(d.rtp.pt == 9, 'G.722 angeboten')
    ok(wait(lambda: 'HD' in text('CState')), 'Anzeige HD: ' + text('CState'))
    time.sleep(6); ok(len(d.rtp.rx) > 200, f'RTP kommt an ({len(d.rtp.rx)} Pakete)'); shot('03_gespraech')
    click('ToolTasten'); time.sleep(.3); shot('04_tasten')
    win.Control(Name='Taste 5', foundIndex=1, searchDepth=14)
    keys = [c for c, _ in ui.WalkControl(win, maxDepth=14) if c.Name == 'Taste 5' and not c.IsOffscreen]; keys[-1].GetPattern(ui.PatternId.InvokePattern).Invoke()
    ok(wait(lambda: 5 in d.rtp.dtmf), 'Tastenton 5 kommt an'); click('ToolTasten')
    click('ToolHalten'); ok(wait(lambda: 'gehalten' in text('CState')), 'Halten'); ok(pbx.reinvites[-1][1] in ('sendonly', 'inactive'), 'Gegenseite sieht Halten: ' + pbx.reinvites[-1][1])
    click('ToolHalten'); ok(wait(lambda: 'gehalten' not in text('CState')), 'Fortsetzen')
    time.sleep(.5); n = len(d.rtp.rx); time.sleep(1); ok(len(d.rtp.rx) > n + 30, 'nach Fortsetzen fließt wieder Ton')
    for _ in range(4): click('ToolFilter'); time.sleep(.4)
    ok(len(d.rtp.rx) > n, 'Filterwechsel im Gespräch')
    click('CHang'); ok(wait(lambda: d.byed), 'Auflegen'); time.sleep(.6)
    j = journal()[0]; ok(j['Result'] == 'Gewählt' and j['Seconds'] >= 5, f"Journal gewählt, {j['Seconds']} s")
    # Stumm wirkt auf das gesendete Signal (PCMA messbar)
    # Umgeleitet: From = Anrufer, PAI = eigene Durchwahl
    a = pbx.invite('"Kollegin Test" <sip:+492211234577@x;user=phone>', 'P-Asserted-Identity: <sip:+492211234500@x>\r\nDiversion: <sip:+492211234500@x>;reason=unconditional\r\n')
    ok(popup().Exists(5), 'Anruffenster erscheint'); ok(text('Who', popup()) == 'Kollegin Test' and '02211234577' in text('Num', popup()), 'Umleitung 1: ' + text('Who', popup()) + ' / ' + text('Num', popup()))
    shot('05_klingelt'); shot('06_popup', popup())
    click('PopYes', popup()); ok(wait(lambda: a.up), 'annehmen'); time.sleep(5)
    pcm = alaw(b''.join(a.rtp.rx)); rms = float(np.sqrt((pcm[-16000:] ** 2).mean())); pk = float(abs(pcm).max()); ok(pk > 500, f'gesendeter Ton enthält Sprache (Spitze {pk:.0f})')
    def rng(i, v): el(i).GetPattern(ui.PatternId.RangeValuePattern).SetValue(v)
    def sent(sec): n = len(a.rtp.rx); time.sleep(sec); x = alaw(b''.join(a.rtp.rx[n:])).astype(float); return 20 * np.log10(np.sqrt((x ** 2).mean()) + 1)
    ok(wait(lambda: 'dB' in text('VMicT')), 'Automatik aktiv: ' + text('VMicT')); ok(not el('VMic').IsEnabled, 'Mikrofonregler bei Automatik gesperrt')
    el('VAuto').GetPattern(ui.PatternId.TogglePattern).Toggle(); time.sleep(.3); ok(el('VMic').IsEnabled and text('VMicT') == '100 %', 'von Hand: ' + text('VMicT'))
    loop = wave.open(wav); dur = loop.getnframes() / 48000; l1 = sent(dur); rng('VMic', 25); time.sleep(.3); l2 = sent(dur); ok(9 < l1 - l2 < 15, f'Mikrofonregler 25 % wirkt ({l2 - l1:.1f} dB)')
    rng('VMic', 0); time.sleep(.3); ok(sent(1) < 20, 'Mikrofonregler 0 % ist still'); rng('VMic', 130); rng('VSpk', 150); time.sleep(.4); shot('15_regler')
    el('VAuto').GetPattern(ui.PatternId.TogglePattern).Toggle(); time.sleep(1.5); s = json.load(open(data + '/settings.json', encoding='utf8')); ok(s['MicVolume'] == 130 and s['SpkVolume'] == 150 and s['AutoGain'], 'Regler werden gespeichert')
    ok(any(x in text('CFilter') for x in ('Lautstärke ist gut', 'leise', 'laut')), 'Hinweis: ' + text('CFilter')); shot('16_auto')
    click('ToolTasten'); time.sleep(.4); shot('17_tasten'); click('ToolTasten')
    click('ToolStumm'); time.sleep(1); n = len(a.rtp.rx); time.sleep(1.5); m = alaw(b''.join(a.rtp.rx[n:])); ok(len(m) > 4000 and abs(m).max() < 40, f'Stumm sendet Stille (Spitze {abs(m).max() if len(m) else -1})')
    click('ToolStumm')
    # Anklopfen, umgeleitet andersherum: From = eigene Durchwahl, PAI = Anrufer
    b = pbx.invite('<sip:+492211234500@x>', 'P-Asserted-Identity: "Chef" <sip:+491701112223@x>\r\n')
    ok(popup().Exists(5) and text('Who', popup()) == 'Chef', 'Umleitung 2 (eigene Durchwahl im From): ' + text('Who', popup())); ok(text('Kind', popup()) == 'Zweiter Anruf klopft an', 'Anklopfen erkannt')
    shot('07_anklopfen'); nav_before = len(pbx.reinvites); click('PopYes', popup())
    ok(wait(lambda: b.up), 'zweiter Anruf angenommen'); ok(wait(lambda: len(pbx.reinvites) > nav_before and pbx.reinvites[-1][1] in ('sendonly', 'inactive')), 'erster wird gehalten')
    time.sleep(.8); ok(text('CName') == 'Chef' and text('OtherName') == 'Kollegin Test', 'Anzeige zwei Gespräche'); shot('08_zwei')
    c = pbx.invite('<sip:+49123400099@x>'); ok(wait(lambda: c.status == 486), 'dritter Anruf bekommt Besetzt')
    click('OtherBtn'); ok(wait(lambda: text('CName') == 'Kollegin Test'), 'Wechseln')
    time.sleep(1); click('OtherBtn'); ok(wait(lambda: text('CName') == 'Chef'), 'zurückwechseln')
    time.sleep(.8); pbx.bye(b); ok(wait(lambda: text('CName') == 'Kollegin Test' and 'gehalten' in text('CState')), 'Gegenseite legt auf, erster bleibt gehalten')
    click('ToolHalten'); ok(wait(lambda: 'gehalten' not in text('CState')), 'erster fortgesetzt'); pbx.bye(a); ok(wait(lambda: not exists('CName')), 'alles aufgelegt')
    # Verpasst / anderswo / abgelehnt / unterdrückt / besetzt
    time.sleep(.5); d1 = pbx.invite('<sip:+4915112345678@x>'); popup().Exists(5); pbx.cancel(d1); ok(wait(lambda: not popup().Exists(.2, .1)), 'Popup verschwindet'); time.sleep(.4); ok(journal()[0]['Result'] == 'Verpasst' and not journal()[0]['Seen'], 'verpasst')
    d2 = pbx.invite('<sip:+4915112345678@x>'); popup().Exists(5); pbx.cancel(d2, 'Reason: SIP;cause=200;text="Call completed elsewhere"\r\n'); time.sleep(1); ok(journal()[0]['Result'] == 'Anderswo', 'anderswo angenommen zählt nicht als verpasst')
    d3 = pbx.invite('<sip:+4915112345678@x>'); popup().Exists(5); click('PopNo', popup()); ok(wait(lambda: d3.status == 603), 'ablehnen sendet 603'); time.sleep(.5); ok(journal()[0]['Result'] == 'Abgelehnt', 'abgelehnt im Journal')
    d4 = pbx.invite('"Anonymous" <sip:anonymous@anonymous.invalid>', 'Privacy: id\r\nP-Asserted-Identity: <sip:+4915199999999@x>\r\n'); popup().Exists(5); ok(text('Who', popup()) == 'Unterdrückte Nummer', 'unterdrückt: ' + text('Who', popup())); pbx.cancel(d4); time.sleep(.8)
    pbx.answer_mode = 'busy'; setv('DialBox', '0800123'); click('CallBtn'); ok(wait(lambda: journal()[0]['Detail'] == 'Besetzt'), 'Besetzt im Journal')
    time.sleep(3.2); pbx.answer_mode = 'never'; setv('DialBox', '0800123'); click('CallBtn'); wait(lambda: len(pbx.out) >= 3); time.sleep(.6); click('CHang'); ok(wait(lambda: pbx.out[-1].cancelled), 'Abbrechen während Wählen'); time.sleep(.6)
    # Kontakt aus Journal
    nav('NavLog'); time.sleep(.4); shot('09_journal')
    rows = el('LogList').GetChildren(); row = [r for r in rows if r.Name.startswith('Kollegin Test')][0]; row.GetPattern(ui.PatternId.SelectionItemPattern).Select(); row.SetFocus()
    h = win.NativeWindowHandle
    ui.SendKeys('{Apps}'); time.sleep(.7)
    items = [c for c, _ in ui.WalkControl(ui.GetRootControl(), maxDepth=4) if c.ControlTypeName == 'MenuItemControl' and c.ProcessId == proc.pid] if False else []
    mi = ui.MenuItemControl(Name='Kontakt erstellen', ProcessId=proc.pid, searchDepth=6)
    ok(mi.Exists(3), 'Rechtsklick-Menü hat "Kontakt erstellen"'); mi.GetPattern(ui.PatternId.InvokePattern).Invoke(); time.sleep(.8)
    cw = ui.WindowControl(Name='Kontakt', ProcessId=proc.pid, searchDepth=3); ok(cw.Exists(4), 'Kontaktfenster'); shot('10_kontakt', cw)
    ok(el('TNum', cw).GetPattern(ui.PatternId.ValuePattern).Value == '+492211234577', 'Nummer übernommen'); setv('TName', 'Anna Beispiel', cw); click('TSave', cw); time.sleep(.6)
    ok(json.load(open(data + '/contacts.json', encoding='utf8'))[0]['Name'] == 'Anna Beispiel', 'Kontakt gespeichert')
    ok(any(r.Name.startswith('Anna Beispiel') for r in el('LogList').GetChildren()), 'Journal zeigt den Kontaktnamen')
    nav('NavCon'); shot('11_kontakte')
    e = pbx.invite('"egal" <sip:02211234577@x>'); popup().Exists(5); ok(text('Who', popup()) == 'Anna Beispiel', 'Anrufer wird über Kontakt erkannt: ' + text('Who', popup())); pbx.cancel(e); time.sleep(.6)
    nav('NavSet'); click('SDark') if False else el('SDark').GetPattern(ui.PatternId.TogglePattern).Toggle(); time.sleep(.5); shot('12_hell_einstellungen'); nav('NavDial'); shot('13_hell_waehlen'); nav('NavLog'); shot('14_hell_journal')
    ok(proc.poll() is None, 'läuft noch')
    log = ''.join(open(os.path.join(data, 'logs', f), encoding='utf8', errors='replace').read() for f in os.listdir(data + '/logs'))
    ok('FEHLER' not in log and 'ABSTURZ' not in log, 'keine Programmfehler im Protokoll'); ok('test-kennwort' not in log, 'kein Kennwort im Protokoll'); ok('cnonce="***"' in log, 'Anmelde-Hashes geschwärzt')
finally:
    proc.kill(); open(tdir + '/pbx.log', 'w', encoding='utf8').write('\n'.join(pbx.log))
print(f'{checks - len(fails)}/{checks} bestanden', fails)
