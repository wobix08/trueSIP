"""Misst die Lautstärkeautomatik bei verschieden lauter Sprache, bei reinen Klicks und bei Rauschen."""
import ctypes as C, sys, wave, numpy as np
d = C.CDLL(sys.argv[1] + '/leitung_core.dll'); w = wave.open(sys.argv[2]); sp = np.frombuffer(w.readframes(w.getnframes()), np.int16).astype(float)
sp = np.concatenate([sp, np.zeros(24000)] * 3)
def run(x, auto=1, g=1.):
    b = np.ascontiguousarray(np.clip(x, -32768, 32767).astype(np.int16)).copy(); d.sp_gain_offline(auto, C.c_float(g), b.ctypes.data_as(C.POINTER(C.c_short)), len(b)); return b.astype(float)
def lvl(x):
    f = x[:len(x) // 480 * 480].reshape(-1, 480); p = (f ** 2).mean(1); p = p[p > p.max() * .003]; return 10 * np.log10(p.mean() / 32768 ** 2)
tail = slice(len(sp) // 3, None); outs = []; base = lvl(sp); bad = 0
for tgt in (-50, -42, -35, -28, -21, -14, -8):
    x = sp * 10 ** ((tgt - base) / 20); o = run(x); L = lvl(o[tail]); outs.append(L); print(f'Sprache rein {lvl(np.clip(x,-32768,32767)):.0f} dB -> raus {L:.1f} dB, Spitze {abs(o).max()/32768:.2f}')
bad += max(outs[1:]) - min(outs[1:]) > 5
rng = np.random.default_rng(2); n = 48000 * 10; cl = np.zeros(n)
for t in range(5000, n - 4000, 8000): cl[t:t + 3600] += rng.normal(size=3600) * np.exp(-np.arange(3600) / 260) * 900
o = run(cl); print(f'nur Klicks: Änderung {20*np.log10(o.std()/cl.std()):.1f} dB'); bad += 20 * np.log10(o.std() / cl.std()) > 2
nz = rng.normal(size=n) * 80; o = run(nz); r = 20 * np.log10(o[n // 2:].std() / nz.std()); print(f'nur Rauschen (-52 dB): Änderung {r:.1f} dB'); bad += r > 2
o = run(sp * .2, 0, .5); r = lvl(o) - lvl(sp * .2); print(f'Hand 50 %: {r:.1f} dB'); bad += abs(r + 6) > .3
print("Fehler:", int(bad)); sys.exit(int(bad))
