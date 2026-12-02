"""Prüft den Kern mit echten Audiogeräten (Mikrofon stumm, nichts gespeichert) und DNS-SRV gegen mockpbx."""
import ctypes as C, sys, time, json, socket, struct, threading
from mockpbx import Pbx
dll = C.CDLL(sys.argv[1] + '/leitung_core.dll'); pbx = Pbx('testlogin', 'test-kennwort')
def dns():
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.bind(('127.0.0.1', 53))
    while True:
        try: q, a = s.recvfrom(1500)
        except ConnectionResetError: continue
        i = 12; L = []
        while q[i]: L.append(q[i + 1:i + 1 + q[i]].decode()); i += q[i] + 1
        typ = struct.unpack('!H', q[i + 1:i + 3])[0]; qd = q[12:i + 5]; name = '.'.join(L); asked.append((name, typ)); rr = b''
        if typ == 33 and name == '_sip._udp.tel.example.test': t = b'\x04node\x07example\x04test\x00'; rr = b'\xc0\x0c' + struct.pack('!HHIHHHH', 33, 1, 60, 6 + len(t), 10, 0, pbx.port) + t
        if typ == 1 and name == 'node.example.test': rr = b'\xc0\x0c' + struct.pack('!HHIH', 1, 1, 60, 4) + bytes([127, 0, 0, 1])
        s.sendto(q[:2] + struct.pack('!HHHHH', 0x8180 if rr else 0x8183, 1, 1 if rr else 0, 0, 0) + qd + rr, a)
asked = []; threading.Thread(target=dns, daemon=True).start()
class SC(C.Structure): _fields_ = [(n, C.c_char_p) for n in 'bindIp nameservers stun recDev playDev testWav'.split()] + [(n, C.c_int) for n in 'transport localPort ec nullAudio nsMode'.split()] + [('nsLim', C.c_float)]
class AC(C.Structure): _fields_ = [(n, C.c_char_p) for n in 'number display auth password domain registrar proxy bindIp'.split()] + [(n, C.c_int) for n in 'regInterval transport srtp useStun'.split()]
ev = []; EV = C.WINFUNCTYPE(None, C.c_char_p); LG = C.WINFUNCTYPE(None, C.c_int, C.c_char_p); e = EV(lambda j: ev.append(json.loads(j))); warn = []
l = LG(lambda lv, t: warn.append((lv, t.decode('utf8', 'replace').strip())))
err = C.create_string_buffer(300); c = SC(b'127.0.0.1', b'127.0.0.1', b'', b'', b'', b'', 0, 0, 1, 0, 2, 100.0)
for rnd in range(2):      # zweimal: prüft auch sauberes Beenden und Neustarten des Kerns
    ev.clear(); print('start', dll.sp_start(C.byref(c), e, l, err, 300), err.value)
    a = AC(b'+492219876543', b'', b'testlogin', b'test-kennwort', b'tel.example.test', b'tel.example.test', b'', b'127.0.0.1', 600, 0, 0, 0); acc = dll.sp_account_add(C.byref(a)); time.sleep(3)
    print('Registrierung über SRV:', [(x['code'], x['expires']) for x in ev if x['ev'] == 'reg'], asked[:4])
    buf = C.create_string_buffer(16000); dll.sp_devices(buf, 16000); print('Geräte:', len(json.loads(buf.value)))
    dll.sp_mute(1); t0 = time.time(); cid = dll.sp_call(acc, b'sip:0301234@tel.example.test'); time.sleep(1.5)
    m, f, u = C.c_int(), C.c_int(), C.c_int(); lv = []; us = []
    for _ in range(50): dll.sp_levels(C.byref(m), C.byref(f), C.byref(u)); lv.append(m.value); us.append(u.value); time.sleep(.1)
    d = pbx.out[-1]; print('Audio:', [x for x in ev if x['ev'].startswith('audio')], 'Mikrofonpegel max', max(lv), 'Filterzeit max je 20 ms:', max(us), 'µs, RTP', len(d.rtp.rx), 'in', round(time.time() - t0, 1), 's, m=text:', 'm=text' in d.offer)
    dll.sp_refresh_devices(); time.sleep(1.5); n = len(d.rtp.rx); time.sleep(1); print('nach Gerätewechsel weiter Ton:', len(d.rtp.rx) - n, 'Pakete/s'); dll.sp_hangup(cid, 0); time.sleep(1); t = time.time(); dll.sp_stop(); print('stop', round(time.time() - t, 1), 's')
for lv, t in warn:
    if lv <= 2 or 'AEC' in t or 'aec' in t: print('  log', lv, t[:140])
