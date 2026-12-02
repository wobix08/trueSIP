"""Kleine Test-Telefonanlage (nur localhost): Registrar mit Digest-Anmeldung, ein- und ausgehende Anrufe, RTP-Echo-Mitschnitt."""
import socket, threading, hashlib, re, random, time, struct

def hval(msg, name):
    m = re.search(r'^%s\s*:\s*(.*)$' % re.escape(name), msg, re.I | re.M)
    return m.group(1).strip() if m else ''

class Rtp:
    def __init__(self, pt):
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); self.s.bind(('127.0.0.1', 0)); self.port = self.s.getsockname()[1]
        self.s.settimeout(.2); self.pt = pt; self.rx = []; self.dtmf = []; self.other = 0; self.dst = None; self.run = True; self.tx = True
        threading.Thread(target=self._rx, daemon=True).start(); threading.Thread(target=self._tx, daemon=True).start()
    def _rx(self):
        while self.run:
            try: d, _ = self.s.recvfrom(2048)
            except Exception: continue
            pt = d[1] & 127
            if pt == self.pt: self.rx.append(d[12:])
            elif pt >= 96:
                if d[1] & 128: self.dtmf.append(d[12])
            else: self.other += 1
    def _tx(self):
        seq = 0; ts = 0
        while self.run:
            if self.dst and self.tx:
                self.s.sendto(struct.pack('!BBHII', 128, self.pt, seq & 65535, ts, 4711) + bytes([0xD5]) * 160, self.dst); seq += 1; ts += 160
            time.sleep(.02)

class Dlg:
    pass

class Pbx:
    def __init__(self, user, pw):
        self.user, self.pw = user, pw
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); self.s.bind(('127.0.0.1', 0)); self.port = self.s.getsockname()[1]
        self.peer = None; self.contact = ''; self.regs = 0; self.rejects = 0; self.dlg = {}; self.out = []; self.answer_mode = 'ok'; self.auto_delay = .4; self.reinvites = []
        self.via_extra = ''; self.nonce = '%x' % random.getrandbits(64); self.log = []
        threading.Thread(target=self.loop, daemon=True).start()
    def send(self, t, addr=None): self.log.append('>> ' + t); self.s.sendto(t.encode(), addr or self.peer)
    def loop(self):
        while True:
            try: d, a = self.s.recvfrom(65535)
            except ConnectionResetError: continue
            t = d.decode('utf8', 'replace')
            if not t.strip(): continue
            self.log.append('<< ' + t)
            try: self.handle(t, a)
            except Exception as e: self.log.append('!! %r' % e)
    def auth_ok(self, t, method):
        h = hval(t, 'Authorization') or hval(t, 'Proxy-Authorization')
        if not h: return False
        p = dict(re.findall(r'(\w+)="?([^",]+)"?', h)); H = lambda x: hashlib.md5(x.encode()).hexdigest()
        a1 = H(f"{p['username']}:{p['realm']}:{self.pw}"); a2 = H(f"{method}:{p['uri']}")
        r = H(f"{a1}:{p['nonce']}:{p['nc']}:{p['cnonce']}:{p['qop']}:{a2}") if 'qop' in p else H(f"{a1}:{p['nonce']}:{a2}")
        return p['username'] == self.user and r == p['response']
    def reply(self, t, a, code, reason, extra='', body='', tag='srv1'):
        vias = '\r\n'.join('Via: ' + v.replace(';rport', ';rport=%d' % a[1]) + self.via_extra for v in re.findall(r'^Via\s*:\s*(.*?)\r?$', t, re.I | re.M)); to = hval(t, 'To')
        if code > 100 and 'tag=' not in to: to += ';tag=' + tag
        if body: extra += 'Content-Type: application/sdp\r\n'
        self.send(f"SIP/2.0 {code} {reason}\r\n{vias}\r\nFrom: {hval(t,'From')}\r\nTo: {to}\r\nCall-ID: {hval(t,'Call-ID')}\r\nCSeq: {hval(t,'CSeq')}\r\nContact: <sip:srv@127.0.0.1:{self.port}>\r\n{extra}Content-Length: {len(body)}\r\n\r\n{body}", a)
    def sdp(self, rtp, direction='sendrecv'):
        name = {8: 'PCMA/8000', 9: 'G722/8000'}[rtp.pt]
        return f"v=0\r\no=- 1 {random.randint(1,9999)} IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio {rtp.port} RTP/AVP {rtp.pt} 101\r\na=rtpmap:{rtp.pt} {name}\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-16\r\na={direction}\r\n"
    def take_sdp(self, t, d):
        m = re.search(r'm=audio (\d+)', t); c = re.search(r'c=IN IP4 (\S+)', t)
        if m: d.rtp.dst = (c.group(1), int(m.group(1))); d.remote_dir = (re.findall(r'^a=(sendrecv|sendonly|recvonly|inactive)', t, re.M) or ['sendrecv'])[0]; d.offer = t
    def handle(self, t, a):
        self.peer = a if not self.peer or not t.startswith('SIP') else self.peer
        cid = hval(t, 'Call-ID'); d = self.dlg.get(cid)
        if t.startswith('SIP/2.0'):
            if not d: return
            code = int(t.split()[1]); cs = hval(t, 'CSeq')
            if 'INVITE' in cs and code >= 180: d.status = code; d.to = hval(t, 'To'); c = hval(t, 'Contact'); d.target = re.search(r'<([^>]+)>', c).group(1) if c else d.target
            if 'INVITE' in cs and code >= 200:
                self.send(f"ACK {d.target} SIP/2.0\r\nVia: SIP/2.0/UDP 127.0.0.1:{self.port};branch={d.branch if code >= 300 else 'z9hG4bK%x' % random.getrandbits(40)}\r\nFrom: {d.frm}\r\nTo: {d.to}\r\nCall-ID: {cid}\r\nCSeq: 1 ACK\r\nMax-Forwards: 70\r\nContent-Length: 0\r\n\r\n")
                if code == 200: self.take_sdp(t, d); d.up = True
            return
        m = t.split()[0]
        if m == 'REGISTER':
            if not self.auth_ok(t, 'REGISTER'):
                if hval(t, 'Authorization') and self.nonce in hval(t, 'Authorization'): self.rejects += 1; return self.reply(t, a, 403, 'Forbidden')
                return self.reply(t, a, 401, 'Unauthorized', f'WWW-Authenticate: Digest realm="test.local",nonce="{self.nonce}",algorithm=MD5,qop="auth"\r\n')
            self.contact = re.search(r'<([^>]+)>', hval(t, 'Contact')).group(1) if '<' in hval(t, 'Contact') else ''; self.regs += 1
            exp = hval(t, 'Expires') or '600'
            return self.reply(t, a, 200, 'OK', f"Expires: {exp}\r\n")
        if m == 'INVITE' and d:            # re-INVITE (Halten/Fortsetzen)
            self.take_sdp(t, d); self.reinvites.append((cid, d.remote_dir))
            ans = {'sendonly': 'recvonly', 'inactive': 'inactive'}.get(d.remote_dir, 'sendrecv')
            return self.reply(t, a, 200, 'OK', '', self.sdp(d.rtp, ans), d.mytag)
        if m == 'INVITE':
            if not self.auth_ok(t, 'INVITE'): return self.reply(t, a, 407, 'Proxy Authentication Required', f'Proxy-Authenticate: Digest realm="test.local",nonce="{self.nonce}",algorithm=MD5,qop="auth"\r\n')
            d = Dlg(); d.rtp = Rtp(9 if 'm=audio' in t and ' 9 ' in re.search(r'm=audio.*', t).group(0) + ' ' else 8); d.up = False; d.status = 0; d.mytag = 'srv%x' % random.getrandbits(24); d.byed = False; d.cancelled = False; d.uas = True; d.ruri = t.split()[1]; d.invite = t
            self.dlg[cid] = d; self.out.append(d); self.take_sdp(t, d); self.reply(t, a, 100, 'Trying'); self.reply(t, a, 180, 'Ringing', tag=d.mytag)
            def later():
                time.sleep(self.auto_delay)
                if d.cancelled: return
                if self.answer_mode == 'ok': self.reply(t, a, 200, 'OK', '', self.sdp(d.rtp), d.mytag); d.up = True
                elif self.answer_mode == 'busy': self.reply(t, a, 486, 'Busy Here', tag=d.mytag)
            threading.Thread(target=later, daemon=True).start(); return
        if m == 'BYE' and d: d.byed = True; d.rtp.run = False
        if m == 'CANCEL' and d: d.cancelled = True; self.reply(t, a, 200, 'OK', tag=d.mytag); return self.reply(d.invite, a, 487, 'Request Terminated', tag=d.mytag)
        if m != 'ACK': self.reply(t, a, 200, 'OK')
    # Anruf an das Telefon, headers = zusätzliche Kopfzeilen
    def invite(self, frm, extra='', pt=8):
        d = Dlg(); d.rtp = Rtp(pt); d.cid = '%x' % random.getrandbits(64); d.branch = 'z9hG4bK%x' % random.getrandbits(40); d.frm = frm + ';tag=%x' % random.getrandbits(32); d.to = f'<{self.contact}>'
        d.target = self.contact; d.up = False; d.status = 0; d.byed = False; d.cancelled = False; d.uas = False; d.mytag = ''; self.dlg[d.cid] = d; b = self.sdp(d.rtp)
        self.send(f"INVITE {self.contact} SIP/2.0\r\nVia: SIP/2.0/UDP 127.0.0.1:{self.port};branch={d.branch}\r\nFrom: {d.frm}\r\nTo: {d.to}\r\nCall-ID: {d.cid}\r\nCSeq: 1 INVITE\r\nMax-Forwards: 70\r\nContact: <sip:srv@127.0.0.1:{self.port}>\r\n{extra}Content-Type: application/sdp\r\nContent-Length: {len(b)}\r\n\r\n{b}")
        return d
    def cancel(self, d, reason=''):
        self.send(f"CANCEL {self.contact} SIP/2.0\r\nVia: SIP/2.0/UDP 127.0.0.1:{self.port};branch={d.branch}\r\nFrom: {d.frm}\r\nTo: <{self.contact}>\r\nCall-ID: {d.cid}\r\nCSeq: 1 CANCEL\r\nMax-Forwards: 70\r\n{reason}Content-Length: 0\r\n\r\n")
    def bye(self, d):
        d.rtp.run = False
        if d.uas:
            inv = d.invite; frm, to, cid = hval(inv, 'To') + ';tag=' + d.mytag, hval(inv, 'From'), hval(inv, 'Call-ID')
        else: frm, to, cid = d.frm, d.to, d.cid
        self.send(f"BYE {d.target if not d.uas else self.contact} SIP/2.0\r\nVia: SIP/2.0/UDP 127.0.0.1:{self.port};branch=z9hG4bK{random.getrandbits(40):x}\r\nFrom: {frm}\r\nTo: {to}\r\nCall-ID: {cid}\r\nCSeq: 9 BYE\r\nMax-Forwards: 70\r\nContent-Length: 0\r\n\r\n")
