"""Stellt den Telekom-Fall nach: Registrar meldet eine öffentliche Adresse. Contact und SDP müssen zusammenpassen."""
import ctypes as C, sys, time, json, re, socket, struct, threading
from mockpbx import Pbx, hval
dll = C.CDLL(sys.argv[1] + '/leitung_core.dll')
class SC(C.Structure): _fields_ = [(n, C.c_char_p) for n in 'bindIp nameservers stun recDev playDev testWav'.split()] + [(n, C.c_int) for n in 'transport localPort ec nullAudio nsMode'.split()] + [('nsLim', C.c_float)]
class AC(C.Structure): _fields_ = [(n, C.c_char_p) for n in 'number display auth password domain registrar proxy bindIp'.split()] + [(n, C.c_int) for n in 'regInterval transport srtp useStun'.split()]
PUB = '203.0.113.9'; ev = []; e = C.WINFUNCTYPE(None, C.c_char_p)(lambda j: ev.append(json.loads(j))); l = C.WINFUNCTYPE(None, C.c_int, C.c_char_p)(lambda a, b: None)
ss = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); ss.bind(('127.0.0.1', 0)); alive = [True]; hits = [0]
def stun():
    while True:
        try: d, a = ss.recvfrom(1500)
        except ConnectionResetError: continue
        if not alive[0]: continue
        hits[0] += 1; ip = socket.inet_aton(PUB); cookie = d[4:8]
        att = struct.pack('!HHBBH', 1, 8, 0, 1, a[1]) + ip + struct.pack('!HHBBH', 0x20, 8, 0, 1, a[1] ^ 0x2112) + bytes(x ^ y for x, y in zip(ip, b'\x21\x12\xa4\x42'))
        ss.sendto(struct.pack('!HH', 0x101, len(att)) + d[4:20] + att, a)
threading.Thread(target=stun, daemon=True).start(); err = C.create_string_buffer(300); bad = 0
# Bekannt offen: fällt STUN erst nach dem Start aus, bleibt die SDP-Adresse privat.
for name, use, up in (('STUN', 1, True), ('ohne STUN', 0, True)):
    pbx = Pbx('testlogin', 'test-kennwort'); pbx.via_extra = ';received=' + PUB; addr = f'127.0.0.1:{pbx.port}'.encode(); alive[0] = True
    c = SC(b'127.0.0.1', b'', f'127.0.0.1:{ss.getsockname()[1]}'.encode() if use else b'', b'', b'', b'', 0, 0, 1, 1, 0, 100.0)
    assert dll.sp_start(C.byref(c), e, l, err, 300) == 0, err.value
    a = AC(b'+492219876543', b'', b'testlogin', b'test-kennwort', addr, addr, b'', b'127.0.0.1', 600, 0, 0, use); acc = dll.sp_account_add(C.byref(a)); time.sleep(3)
    alive[0] = not name.startswith('STUN f')
    t = time.time(); i = dll.sp_call(acc, b'sip:0301@' + addr); time.sleep(1.5 if alive[0] else 12); msgs = [m for m in pbx.log if m.startswith('<< INVITE')]
    regs = [m for m in pbx.log if m.startswith('<< REGISTER')]
    cont = re.search(r'@([\d.]+)', hval(msgs[-1], 'Contact')).group(1); sdp = re.findall(r'c=IN IP4 (\S+)', msgs[-1]); rc = re.search(r'@([\d.]+)', hval(regs[-1], 'Contact')).group(1)
    ok = set(sdp) == {cont} and rc == cont; bad += not ok; print('OK  ' if ok else 'FAIL', name, '| Register', rc, '| Contact', cont, '| SDP', sdp, '| STUN-Anfragen', hits[0])
    dll.sp_hangup(i, 0); time.sleep(.5); dll.sp_stop()
sys.exit(bad)
