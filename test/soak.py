"""Dauertest: viele kurze Anrufe, zufällig ein-/ausgehend, Halten, Filterwechsel, Neustarts. Ohne echtes Audiogerät."""
import ctypes as C, sys, time, json, random, os
from mockpbx import Pbx
import psutil
dll = C.CDLL(sys.argv[1] + '/leitung_core.dll'); pbx = Pbx('testlogin', 'test-kennwort')
class SC(C.Structure): _fields_ = [(n, C.c_char_p) for n in 'bindIp nameservers stun recDev playDev testWav'.split()] + [(n, C.c_int) for n in 'transport localPort ec nullAudio nsMode'.split()] + [('nsLim', C.c_float)]
class AC(C.Structure): _fields_ = [(n, C.c_char_p) for n in 'number display auth password domain registrar proxy bindIp'.split()] + [(n, C.c_int) for n in 'regInterval transport srtp useStun'.split()]
ev = []; e = C.WINFUNCTYPE(None, C.c_char_p)(lambda j: ev.append(json.loads(j))); l = C.WINFUNCTYPE(None, C.c_int, C.c_char_p)(lambda a, b: None)
err = C.create_string_buffer(300); c = SC(b'127.0.0.1', b'', b'', b'', b'', sys.argv[2].encode(), 0, 0, 1, 1, 2, 100.0); addr = f'127.0.0.1:{pbx.port}'.encode()
def start(): assert dll.sp_start(C.byref(c), e, l, err, 300) == 0; a = AC(b'+492219876543', b'', b'testlogin', b'test-kennwort', addr, addr, b'', b'127.0.0.1', 600, 0, 0, 0); r = dll.sp_account_add(C.byref(a)); time.sleep(.5); return r
acc = start(); t0 = time.time(); n = good = 0; p = psutil.Process(); mem = []; T = float(sys.argv[3])
while time.time() - t0 < T:
    n += 1; ev.clear()
    if random.random() < .5: i = dll.sp_call(acc, b'sip:0301@' + addr); time.sleep(.9); d = pbx.out[-1]
    else:
        d = pbx.invite('<sip:+4915112345678@x>', pt=random.choice([8, 9])); time.sleep(.25); i = [x['id'] for x in ev if x['ev'] == 'incoming'][-1]; dll.sp_answer(i); time.sleep(.6)
    dll.sp_set_ns(random.randint(0, 2), C.c_float(100)); dll.sp_hold(i, 1); time.sleep(.2); dll.sp_hold(i, 0); time.sleep(.5); k = len(d.rtp.rx); time.sleep(.3); good += d.up and len(d.rtp.rx) > k
    (pbx.bye(d) if random.random() < .5 else dll.sp_hangup(i, 0)); d.rtp.run = False; time.sleep(.2); d.rtp.s.close() if False else None
    if n % 15 == 0: dll.sp_stop(); acc = start()
    if n % 10 == 0: mem.append(round(p.memory_info().rss / 1e6)); pbx.log.clear(); [setattr(x.rtp, 'rx', []) for x in pbx.dlg.values()]
dll.sp_stop(); print(f'{good}/{n} Anrufe mit Ton, Speicher MB: {mem}')
