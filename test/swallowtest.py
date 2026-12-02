"""Wie viel Sprache geht verloren? Vergleicht Sprachrahmen (20 ms) vor und nach Filter bzw. Echounterdrückung."""
import ctypes as C, sys, wave, numpy as np
d = C.CDLL(sys.argv[1] + '/leitung_core.dll'); w = wave.open(sys.argv[2]); sp = np.frombuffer(w.readframes(w.getnframes()), np.int16).astype(float); sp *= 8000 / abs(sp).max()
sp = np.concatenate([np.zeros(48000), sp, np.zeros(48000)]); n = len(sp) // 960 * 960; sp = sp[:n]; rng = np.random.default_rng(4); cl = np.zeros(n); t = 3000
while t < n - 4000:
    cl[t:t + 3600] += rng.normal(size=3600) * np.exp(-np.arange(3600) / 260) * rng.uniform(2500, 6000); t += int(rng.uniform(5000, 11000))
P = lambda a: a.ctypes.data_as(C.POINTER(C.c_short)); I = lambda x: np.ascontiguousarray(np.clip(x, -32768, 32767).astype(np.int16)).copy()
def ns(x, m, lim):
    a = I(x); o = np.zeros(n, np.int16); assert d.sp_ns_offline(m, C.c_float(lim), P(a), P(o), n); return o.astype(float)
def band(x, lo=200, hi=3800):      # Telefonband
    X = np.fft.rfft(x); f = np.fft.rfftfreq(len(x), 1 / 48000); X[(f < lo) | (f > hi)] = 0; return np.fft.irfft(X, len(x))
def rep(name, o, lag):
    a = band(sp); b = band(np.roll(o, -lag)); A = (a.reshape(-1, 960) ** 2).mean(1); B = (b.reshape(-1, 960) ** 2).mean(1); m = A > A.max() * 10 ** -3.5; loud = A > A.max() * 10 ** -2; g = 10 * np.log10((B + 1) / (A + 1))
    runs = []; k = 0
    for v in (g < -12) & m:
        if v: k += 1
        else: k and runs.append(k); k = 0
    print(f'{name:44s} laute Sprache verloren {100*(g[loud]<-12).mean():5.1f} %, alle {100*(g[m]<-12).mean():5.1f} %, längste Lücke {20*max(runs+[0])} ms, Pegel {np.median(g[loud]):.1f} dB')
print('Anteil Sprachrahmen, die um mehr als 12 dB leiser werden:')
for scale, sn in ((1, 'normal'), (.1, 'leise (-20 dB)'), (.03, 'sehr leise (-30 dB)')):
    for m, nm, lag in ((2, 'DeepFilter', 1440), (1, 'RNNoise', 960)):
        for lim, ln in ((100, 'voll'), (18, 'sanft')):
            rep(f'{nm} {ln}, {sn}, still', ns(sp * scale, m, lim) / scale, lag)
    for m, nm, lag in ((2, 'DeepFilter', 1440), (1, 'RNNoise', 960)):
        for lim, ln in ((100, 'voll'), (18, 'sanft')): rep(f'{nm} {ln}, {sn}, mit Tippen', ns(sp * scale + cl * scale, m, lim) / scale, lag)
class SC(C.Structure): _fields_ = [(x, C.c_char_p) for x in 'bindIp nameservers stun recDev playDev testWav'.split()] + [(x, C.c_int) for x in 'transport localPort ec nullAudio nsMode'.split()] + [('nsLim', C.c_float)]
e = C.WINFUNCTYPE(None, C.c_char_p)(lambda j: None); l = C.WINFUNCTYPE(None, C.c_int, C.c_char_p)(lambda a, b: None); err = C.create_string_buffer(300); c = SC(b'127.0.0.1', b'', b'', b'', b'', b'', 0, 0, 1, 1, 0, 100.); assert d.sp_start(C.byref(c), e, l, err, 300) == 0
amb = rng.normal(size=n) * 12
def aec(far, mic): f = I(far); m = I(mic); assert d.sp_aec_offline(P(f), P(m), n); return m.astype(float)
other = np.roll(sp[::-1], 7000)
def lag(o): x = np.fft.irfft(np.fft.rfft(o, 2 * n) * np.conj(np.fft.rfft(sp, 2 * n))); return int(np.argmax(x[:9600]))
for nm, far, leak in (('Echo-Unterdr., Gegenseite still', sp * 0, 0), ('Echo-Unterdr., Selbsttest 400 ms, kein Leck', np.roll(sp, 19200), 0), ('Echo-Unterdr., Selbsttest 400 ms, Leck -30 dB', np.roll(sp, 19200), .03), ('Echo-Unterdr., beide reden, kein Leck', other, 0), ('Echo-Unterdr., beide reden, Leck -40 dB', other, .01), ('Echo-Unterdr., beide reden, Leck -30 dB', other, .03)):
    o = aec(far, sp + amb + leak * np.roll(far, 480)); L = lag(o); rep(nm + f' ({L/48:.0f} ms)', o, L)
d.sp_stop()
