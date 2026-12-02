# Misst beide Filter an Sprache plus Tastaturklicks. Aufruf: filtertest.py <ordner mit dlls> <sprache.wav 48k mono>
import ctypes, sys, wave, numpy as np, time
d, wavp = sys.argv[1:3]
dll = ctypes.CDLL(d + "/leitung_core.dll")
w = wave.open(wavp); assert w.getframerate() == 48000 and w.getnchannels() == 1
sp = np.frombuffer(w.readframes(w.getnframes()), np.int16).astype(float); sp = sp / np.abs(sp).max() * 9000
pad = 48000 * 4; sp = np.concatenate([np.zeros(pad), sp, np.zeros(pad)]); n = len(sp); rng = np.random.default_rng(1)
clicks = np.zeros(n); t = 24000
while t < n - 6000:
    L = 3600; e = np.exp(-np.arange(L) / 260.) ; x = rng.normal(size=L) * e
    x += .6 * np.sin(2 * np.pi * rng.uniform(1800, 4200) * np.arange(L) / 48000) * np.exp(-np.arange(L) / 400.)
    b = int(rng.uniform(2500, 3400)); x[b:] += .5 * rng.normal(size=L - b) * np.exp(-np.arange(L - b) / 150.)
    clicks[t:t + L] += x * rng.uniform(4000, 8000); t += int(rng.uniform(5000, 11000))
mix = np.clip(sp + clicks, -32000, 32000).astype(np.int16)
def run(mode, sig, lim=100.):
    out = np.zeros(n, np.int16); p = lambda a: a.ctypes.data_as(ctypes.POINTER(ctypes.c_short))
    s = np.ascontiguousarray(sig.astype(np.int16)); t0 = time.time()
    ok = dll.sp_ns_offline(mode, ctypes.c_float(lim), p(s), p(out), n); return ok, out.astype(float), (time.time() - t0) / (n / 48000)
db = lambda a, b: 20 * np.log10((np.sqrt(np.mean(a ** 2)) + 1e-9) / (np.sqrt(np.mean(b ** 2)) + 1e-9))
for m, nm in ((1, "RNNoise"), (2, "DeepFilterNet")):
    ok, o, rt = run(m, mix); _, clean, _ = run(m, sp)
    c = np.fft.irfft(np.fft.rfft(clean, 2 * n) * np.conj(np.fft.rfft(sp, 2 * n))); lag = int(np.argmax(c[:9600]))
    gap = slice(48000, pad - 4800); mid = slice(pad, n - pad - lag)
    a = sp[mid]; al = lambda y: y[pad + lag:n - pad]; y = al(o); k = (y @ a) / (a @ a); sdr = db(k * a, y - k * a); k0 = (mix[mid] @ a) / (a @ a); sdr0 = db(k0 * a, mix[mid] - k0 * a)
    print(f"{nm}: ok={ok} Rechenzeit {rt*100:.1f}% eines Kerns, Verzoegerung {lag/48:.1f} ms, Klicks in Pausen {db(o[gap], mix[gap].astype(float)):.1f} dB, Sprache sauber {db(al(clean), a):.1f} dB, SDR vorher {sdr0:.1f} nachher {sdr:.1f} dB")
    _, o2, _ = run(m, mix, 18.); print(f"   Staerke sanft: Klicks in Pausen {db(o2[gap], mix[gap].astype(float)):.1f} dB")
wave_out = wave.open(wavp.replace(".wav", "_mix.wav"), "wb"); wave_out.setnchannels(1); wave_out.setsampwidth(2); wave_out.setframerate(48000); wave_out.writeframes(mix.tobytes())
