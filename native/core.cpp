// trueSIP core (früher Leitung): PJSUA plus a capture filter chain (AEC3 -> RNNoise/DeepFilterNet).
// Every exported function is expected to be called from ONE control thread.
#include <pjsua-lib/pjsua.h>
#include <pjmedia/tonegen.h>
#include <windows.h>
#include <string>
#include <vector>
#include <map>
#include <mutex>
#include <thread>
#include <condition_variable>
#include <deque>
#include <functional>
#include <atomic>
#include <memory>
#include <cmath>
#include <algorithm>
extern "C" {
#include "rnnoise.h"
}

#define API extern "C" __declspec(dllexport)
typedef void (__stdcall *EventCb)(const char *json);
typedef void (__stdcall *LogCb)(int level, const char *text);

static EventCb g_event;
static LogCb   g_log;

// ---------------------------------------------------------------- helpers
static std::string jesc(const std::string &s) {
    std::string o;
    for (unsigned char c : s) {
        if (c == '"') o += "\\\""; else if (c == '\\') o += "\\\\";
        else if (c < 0x20) { char b[8]; snprintf(b, 8, "\\u%04x", c); o += b; }
        else o += (char)c;
    }
    return o;
}
static std::string S(const pj_str_t &s) { return std::string(s.ptr ? s.ptr : "", s.slen > 0 ? s.slen : 0); }
static std::string utf8(const char *ansi) {   // device names arrive in the ANSI code page
    wchar_t w[512]; char u[1024];
    if (!MultiByteToWideChar(CP_ACP, 0, ansi, -1, w, 512)) return ansi;
    if (!WideCharToMultiByte(CP_UTF8, 0, w, -1, u, 1024, 0, 0)) return ansi;
    return u;
}
static void emit(const std::string &j) { if (g_event) g_event(j.c_str()); }
static void ensure_thread() {
    static thread_local pj_thread_desc desc;
    static thread_local pj_thread_t *t;
    if (!pj_thread_is_registered()) { pj_bzero(desc, sizeof desc); pj_thread_register("ctl", desc, &t); }
}

// ---------------------------------------------------------------- noise filters
enum { NS_OFF = 0, NS_RNNOISE = 1, NS_DFN = 2, NS_BLEND = 3 };
static const int FR = 480;   // 10 ms at 48 kHz, native frame of both filters

struct DfnApi {
    void *(*create)(float); size_t (*frame_length)(void *); void (*set_lim)(void *, float);
    int (*process)(void *, const float *, float *); void (*destroy)(void *); bool ok = false;
    DfnApi() {
        HMODULE self = 0; wchar_t p[MAX_PATH];
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&utf8, &self);
        GetModuleFileNameW(self, p, MAX_PATH);
        std::wstring d(p); d = d.substr(0, d.find_last_of(L'\\') + 1) + L"nsfilter.dll";
        HMODULE m = LoadLibraryW(d.c_str());
        if (!m) return;
        create = (decltype(create))GetProcAddress(m, "dfn_create");
        frame_length = (decltype(frame_length))GetProcAddress(m, "dfn_frame_length");
        set_lim = (decltype(set_lim))GetProcAddress(m, "dfn_set_atten_lim");
        process = (decltype(process))GetProcAddress(m, "dfn_process");
        destroy = (decltype(destroy))GetProcAddress(m, "dfn_destroy");
        ok = create && frame_length && set_lim && process && destroy;
    }
};
static DfnApi &dfn() { static DfnApi a; return a; }

// Tells speech from pauses on DeepFilterNet's output, where key clicks are already gone: open while the level stays
// within 30 dB of the learned speech level, plus 150 ms.
struct SpeechGate {
    float speech_db = -100, cur = 0; int run = 0, hold = 0;
    float step(const float *x) {                // samples +-1, returns the new gate value 0..1
        double e = 0; for (int i = 0; i < FR; i++) e += (double)x[i] * x[i];
        float db = (float)(10 * log10(e / FR + 1e-12));
        run = db > -70 && db > speech_db - 30 ? (std::min)(run + 1, 100) : 0;
        if (run >= 5) { float pw = powf(10, speech_db / 10), p = powf(10, db / 10); speech_db = 10 * log10f(pw + (p - pw) * (p > pw ? .1f : .005f) + 1e-12f); }
        hold = run >= 3 ? 15 : (std::max)(hold - 1, 0);
        float t = hold > 0 ? 1.f : 0.f; return cur += (t - cur) * (t > cur ? .5f : .25f);
    }
};
struct Filter {
    int mode; float lim;
    DenoiseState *rn = nullptr; void *df = nullptr;
    std::vector<float> delay = std::vector<float>(2 * FR, 0.f); int dpos = 0;   // dry path, aligned to the 20 ms RNNoise latency
    float in_db = -45, pre = 1.f; std::pair<float, float> hist[3] = {{1.f, 1.f}, {1.f, 1.f}, {1.f, 1.f}}; int hpos = 0;
    static constexpr float SHARE = .35f;        // blend: how much RNNoise is mixed in while speaking
    SpeechGate gate; std::vector<float> rnout = std::vector<float>(FR, 0.f);   // RNNoise output, 10 ms later: both filters then lag 30 ms
    Filter(int m, float l) : mode(m), lim(l) {
        if (mode == NS_RNNOISE || mode == NS_BLEND) rn = rnnoise_create(nullptr);
        if ((mode == NS_DFN || mode == NS_BLEND) && dfn().ok) {
            df = dfn().create(lim);
            if (df && dfn().frame_length(df) != (size_t)FR) { dfn().destroy(df); df = nullptr; }
        }
        // Run silence through so the first real frame does not pay for lazy initialisation.
        short z[FR] = {0}; for (int i = 0; i < 20; i++) process(z, z);
    }
    ~Filter() { if (rn) rnnoise_destroy(rn); if (df) dfn().destroy(df); }
    bool usable() const { return mode == NS_OFF || (mode == NS_BLEND ? rn && df : rn || df); }
    static short clip(float f) { return (short)(f > 32767.f ? 32767.f : f < -32768.f ? -32768.f : f); }
    void process(const short *in, short *out) {
        float a[FR], b[FR];
        if (rn && !df) {
            for (int i = 0; i < FR; i++) a[i] = in[i];
            rnnoise_process_frame(rn, b, a);
            float g = lim >= 99.f ? 0.f : powf(10.f, -lim / 20.f);
            for (int i = 0; i < FR; i++) { float &d = delay[dpos + i]; float w = b[i] * (1 - g) + d * g; d = a[i]; out[i] = clip(w); }
            dpos = (dpos + FR) % (2 * FR);
        } else if (df) {
            // DeepFilterNet drops quiet speech, so it always gets speech at a normal level. The gain is undone
            // afterwards with the same 30 ms delay the filter has.
            double e = 0; for (int i = 0; i < FR; i++) e += (double)in[i] * in[i];
            float db = (float)(10 * log10(e / FR / (32768. * 32768.) + 1e-12));
            in_db = db > in_db ? in_db + (db - in_db) * .15f : (std::max)(in_db - .06f, -60.f);   // fast up, 6 dB/s down
            float want = powf(10, (std::max)(0.f, (std::min)(36.f, -24.f - in_db)) / 20), g0 = pre;
            want = (std::max)(g0 * .8f, (std::min)(g0 * 1.05f, want));
            for (int i = 0; i < FR; i++) a[i] = in[i] / 32768.f * (g0 + (want - g0) * i / FR);
            pre = want;
            std::pair<float, float> back = hist[hpos]; hist[hpos] = {g0, want}; hpos = (hpos + 1) % 3;
            float r[FR], rin[FR];
            if (rn) { for (int i = 0; i < FR; i++) rin[i] = in[i]; rnnoise_process_frame(rn, r, rin); }
            if (dfn().process(df, a, b)) {
                for (int i = 0; i < FR; i++) b[i] /= back.first + (back.second - back.first) * i / FR;
                if (rn) {   // DeepFilterNet alone ducks syllables, RNNoise alone lets clicks through: mix only while speaking
                    float s0 = gate.cur * SHARE, s1 = gate.step(b) * SHARE;
                    for (int i = 0; i < FR; i++) { float w = s0 + (s1 - s0) * i / FR; b[i] += w * (rnout[i] / 32768.f - b[i]); rnout[i] = r[i]; }
                }
                for (int i = 0; i < FR; i++) out[i] = clip(b[i] * 32768.f);
            } else if (in != out) memcpy(out, in, FR * 2);
        } else if (in != out) memcpy(out, in, FR * 2);
    }
};

// ---------------------------------------------------------------- volume
static float softclip(float x) {            // linear up to 0.75 full scale, never exceeds 1
    float a = fabsf(x); if (a <= .75f) return x;
    float y = .75f + .25f * tanhf((a - .75f) / .25f); return x < 0 ? -y : y;
}
// Brings speech to a constant level. Adapts only on sustained speech, so pauses and key clicks are not pulled up.
struct Leveler {
    static constexpr float TARGET = -21.f, MAXUP = 24.f, MAXDOWN = -18.f;
    float gain = 0, cur = 1.f, floor_db = -60, speech_db = -100; int run = 0; float out_db = -100;
    void process(short *s, bool automatic, float manual) {
        double e = 0; for (int i = 0; i < FR; i++) e += (double)s[i] * s[i];
        float db = (float)(10 * log10(e / FR / (32768. * 32768.) + 1e-12));
        floor_db = db < floor_db ? db : (std::min)(floor_db + .02f, -45.f);       // slowly rising minimum
        if (floor_db < -90) floor_db = -90;
        bool voiced = db > -55 && db > floor_db + 9;
        run = voiced ? (std::min)(run + 1, 100) : (std::max)(run - 3, 0);
        if (run >= 8) {                                                           // at least 80 ms of signal
            float pw = powf(10, speech_db / 10), x = powf(10, db / 10), k = speech_db < -90 ? 1.f : x > pw ? .04f : .008f;
            speech_db = 10 * log10f(pw + (x - pw) * k + 1e-12f);
            float want = (std::max)(MAXDOWN, (std::min)(MAXUP, TARGET - speech_db)), d = want - gain;
            gain += (std::max)(-.25f, (std::min)(.08f, d * .1f));                 // max 8 dB/s up, 25 dB/s down
        }
        float tgt = automatic ? powf(10, gain / 20) : manual;
        float step = (tgt - cur) / FR;
        for (int i = 0; i < FR; i++) { cur += step; s[i] = (short)(softclip(s[i] * cur / 32768.f) * 32767.f); }
        cur = tgt;
        if (run >= 8) { float o = speech_db + 20 * log10f((std::max)(tgt, 1e-4f)); out_db = o; }
    }
};
static Leveler g_lev;
static std::atomic<bool> g_auto{true};
static std::atomic<float> g_mic_gain{1.f}, g_spk_gain{1.f}, g_info_gain{0.f}, g_info_out{-100.f};
static void spk_apply(short *s, int n) {
    static float cur = 1.f; float tgt = g_spk_gain, step = (tgt - cur) / n;
    if (cur == 1.f && tgt == 1.f) return;
    for (int i = 0; i < n; i++) { cur += step; s[i] = (short)(softclip(s[i] * cur / 32768.f) * 32767.f); }
    cur = tgt;
}
static std::mutex g_fmx;                 // guards g_filter pointer, held only for a swap/copy
static std::shared_ptr<Filter> g_filter;
static int g_ns_mode = NS_DFN; static float g_ns_lim = 100.f;
static std::atomic<bool> g_mute{false};
static std::atomic<int> g_mic_level{0};
static std::atomic<int> g_proc_us{0};    // worst filter time per 20 ms frame (since last query)
static std::atomic<int> g_out_level{0};

// ---------------------------------------------------------------- audio worker
struct Worker {
    std::thread t; std::mutex m; std::condition_variable cv; std::deque<std::function<void()>> q; bool stop = false;
    void start() { stop = false; t = std::thread([this] { run(); }); }
    void post(std::function<void()> f) { { std::lock_guard<std::mutex> l(m); q.push_back(std::move(f)); } cv.notify_one(); }
    void join() { { std::lock_guard<std::mutex> l(m); stop = true; } cv.notify_one(); if (t.joinable()) t.join(); q.clear(); }
    void run() {
        ensure_thread();
        for (;;) {
            std::function<void()> f;
            { std::unique_lock<std::mutex> l(m); cv.wait(l, [this] { return stop || !q.empty(); });
              if (q.empty()) return; f = std::move(q.front()); q.pop_front(); }
            f();
        }
    }
};
static Worker g_w;
static pj_pool_t *g_pool;
static pjmedia_port *g_conf;             // conference master port
static pjmedia_port g_fport;             // our filter port
static pj_pool_t *g_snd_pool; static pjmedia_snd_port *g_snd; static pjmedia_master_port *g_master; static pjmedia_port *g_wav;
static std::string g_rec_dev, g_play_dev, g_test_wav; static int g_ec = 1; static bool g_null_audio = false;
static pjmedia_port *g_tone; static int g_tone_slot = -1;
static const int SPF = 960;

static pj_status_t fp_get(pjmedia_port *, pjmedia_frame *f) {
    pj_status_t r = pjmedia_port_get_frame(g_conf, f);
    if (r == PJ_SUCCESS && f->type == PJMEDIA_FRAME_TYPE_AUDIO) spk_apply((short *)f->buf, (int)f->size / 2);
    return r;
}
static pj_status_t fp_put(pjmedia_port *, pjmedia_frame *f) {
    static short buf[SPF];
    if (f->type != PJMEDIA_FRAME_TYPE_AUDIO || f->size != SPF * 2) return pjmedia_port_put_frame(g_conf, f);
    const short *in = (const short *)f->buf;
    int pk = 0; for (int i = 0; i < SPF; i++) { int a = abs(in[i]); if (a > pk) pk = a; }
    std::shared_ptr<Filter> flt; { std::lock_guard<std::mutex> l(g_fmx); flt = g_filter; }
    LARGE_INTEGER a, b, hz; QueryPerformanceCounter(&a);
    if (flt) { flt->process(in, buf); flt->process(in + FR, buf + FR); } else memcpy(buf, in, SPF * 2);
    g_lev.process(buf, g_auto, g_mic_gain); g_lev.process(buf + FR, g_auto, g_mic_gain);
    g_info_gain = g_lev.gain; g_info_out = g_lev.out_db;
    QueryPerformanceCounter(&b); QueryPerformanceFrequency(&hz);
    int us = (int)((b.QuadPart - a.QuadPart) * 1000000 / hz.QuadPart);
    if (us > g_proc_us) g_proc_us = us;
    int po = 0; for (int i = 0; i < SPF; i++) { int v = abs(buf[i]); if (v > po) po = v; }
    if (g_mute) { memset(buf, 0, sizeof buf); }
    g_mic_level = pk; g_out_level = po;
    pjmedia_frame n = *f; n.buf = buf; n.size = SPF * 2;
    return pjmedia_port_put_frame(g_conf, &n);
}
static void rebuild_filter() {
    auto f = std::make_shared<Filter>(g_ns_mode, g_ns_lim);
    if (!f->usable()) emit("{\"ev\":\"error\",\"text\":\"Der gewaehlte Geraeuschfilter konnte nicht geladen werden.\"}");
    std::lock_guard<std::mutex> l(g_fmx); g_filter = f;
}
static int find_dev(const std::string &name, bool cap, const char *drv) {
    unsigned n = pjmedia_aud_dev_count(); int def = -1;
    for (unsigned i = 0; i < n; i++) {
        pjmedia_aud_dev_info inf;
        if (pjmedia_aud_dev_get_info(i, &inf) != PJ_SUCCESS || strcmp(inf.driver, drv)) continue;
        if ((cap ? inf.input_count : inf.output_count) == 0) continue;
        if (def < 0) def = i;                        // first entry of each driver is the Windows default
        if (!name.empty() && utf8(inf.name) == name) return i;
    }
    return def;
}
static void close_snd() {
    if (g_snd) { pjmedia_snd_port_disconnect(g_snd); pjmedia_snd_port_destroy(g_snd); g_snd = nullptr; }
    if (g_master) { pjmedia_master_port_stop(g_master); pjmedia_master_port_destroy(g_master, PJ_FALSE); g_master = nullptr; }
    if (g_wav) { pjmedia_port_destroy(g_wav); g_wav = nullptr; }
    if (g_snd_pool) { pj_pool_release(g_snd_pool); g_snd_pool = nullptr; }
    g_mic_level = 0; g_out_level = 0;
}
static pj_status_t open_with(const char *drv) {
    int rec = find_dev(g_rec_dev, true, drv), play = find_dev(g_play_dev, false, drv);
    if (rec < 0 || play < 0) return PJMEDIA_EAUD_NODEV;
    pjmedia_snd_port_param prm; pjmedia_snd_port_param_default(&prm);
    pj_status_t st = pjmedia_aud_dev_default_param(rec, &prm.base);
    if (st) return st;
    prm.base.dir = PJMEDIA_DIR_CAPTURE_PLAYBACK; prm.base.rec_id = rec; prm.base.play_id = play;
    prm.base.clock_rate = 48000; prm.base.channel_count = 1; prm.base.samples_per_frame = SPF; prm.base.bits_per_sample = 16;
    prm.options = 0; prm.base.flags &= ~(unsigned)(PJMEDIA_AUD_DEV_CAP_EC | PJMEDIA_AUD_DEV_CAP_EC_TAIL);
    st = pjmedia_snd_port_create2(g_snd_pool, &prm, &g_snd);
    if (st) { g_snd = nullptr; return st; }
    if (g_ec) {
        pj_status_t e = pjmedia_snd_port_set_ec(g_snd, g_snd_pool, 200, PJMEDIA_ECHO_WEBRTC_AEC3);
        if (e) PJ_PERROR(2, ("core", e, "AEC3 not available"));
    }
    st = pjmedia_snd_port_connect(g_snd, &g_fport);
    if (st) { pjmedia_snd_port_destroy(g_snd); g_snd = nullptr; }
    return st;
}
static bool is_open() { return g_snd || g_master; }
static void open_snd() {
    if (is_open()) return;
    g_snd_pool = pjsua_pool_create("snd", 4000, 4000);
    pj_status_t st;
    if (g_null_audio) {     // automated tests: no real device is touched
        st = g_test_wav.empty() ? pjmedia_null_port_create(g_snd_pool, 48000, 1, SPF, 16, &g_wav)
                                : pjmedia_wav_player_port_create(g_snd_pool, g_test_wav.c_str(), 20, 0, 0, &g_wav);
        if (!st) st = pjmedia_master_port_create(g_snd_pool, g_wav, &g_fport, 0, &g_master);
        if (!st) st = pjmedia_master_port_start(g_master);
    } else {
        st = open_with("WASAPI");
        if (st) { PJ_PERROR(2, ("core", st, "WASAPI open failed, trying WMME")); st = open_with("WMME"); }
    }
    if (st) {
        char e[PJ_ERR_MSG_SIZE]; pj_strerror(st, e, sizeof e);
        close_snd();
        emit("{\"ev\":\"audio_error\",\"text\":\"" + jesc(utf8(e)) + "\"}");
    } else emit("{\"ev\":\"audio_open\"}");
}
static void audio_sync() {     // open while any call needs audio, close when idle
    g_w.post([] {
        pjsua_call_id ids[PJSUA_MAX_CALLS]; unsigned n = PJSUA_MAX_CALLS; bool need = false;
        if (pjsua_enum_calls(ids, &n) != PJ_SUCCESS) n = 0;
        for (unsigned i = 0; i < n; i++) {
            pjsua_call_info ci;
            if (pjsua_call_get_info(ids[i], &ci) != PJ_SUCCESS) continue;
            if (ci.role == PJSIP_ROLE_UAC && ci.state >= PJSIP_INV_STATE_CALLING && ci.state < PJSIP_INV_STATE_DISCONNECTED) need = true;
            if (ci.state == PJSIP_INV_STATE_CONNECTING || ci.state == PJSIP_INV_STATE_CONFIRMED) need = true;
        }
        if (need) open_snd(); else close_snd();
    });
}

// ---------------------------------------------------------------- tones
static void tone_play(const std::vector<pjmedia_tone_desc> &d, bool loop) {
    if (!g_tone) return;
    pjmedia_tonegen_stop(g_tone);
    pjmedia_tonegen_play(g_tone, (unsigned)d.size(), d.data(), loop ? PJMEDIA_TONEGEN_LOOP : 0);
}
static pjmedia_tone_desc td(int f1, int f2, int on, int off, int vol) {
    pjmedia_tone_desc t; pj_bzero(&t, sizeof t);
    t.freq1 = (short)f1; t.freq2 = (short)f2; t.on_msec = (short)on; t.off_msec = (short)off; t.volume = (short)vol; return t;
}
static std::atomic<int> g_ringback_call{-1};
static void ringback(int call) { if (g_ringback_call.exchange(call) == -1) tone_play({td(425, 0, 1000, 4000, 3500)}, true); }
static void ringback_stop(int call) { int c = call; if (g_ringback_call.compare_exchange_strong(c, -1) && g_tone) pjmedia_tonegen_stop(g_tone); }

// ---------------------------------------------------------------- SIP callbacks
static std::mutex g_rmx; static std::map<std::string, std::string> g_reason;   // Call-ID -> Reason header
static pj_bool_t sniff(pjsip_rx_data *r) {
    pjsip_msg *m = r->msg_info.msg;
    if (m->type == PJSIP_REQUEST_MSG && (m->line.req.method.id == PJSIP_CANCEL_METHOD || m->line.req.method.id == PJSIP_BYE_METHOD)) {
        pj_str_t n = pj_str((char *)"Reason");
        pjsip_generic_string_hdr *h = (pjsip_generic_string_hdr *)pjsip_msg_find_hdr_by_name(m, &n, 0);
        if (h && r->msg_info.cid) { std::lock_guard<std::mutex> l(g_rmx); if (g_reason.size() > 50) g_reason.clear(); g_reason[S(r->msg_info.cid->id)] = S(h->hvalue); }
    }
    return PJ_FALSE;
}
static pjsip_module g_mod;
static void init_mod() {
    pj_bzero(&g_mod, sizeof g_mod);
    g_mod.name = pj_str((char *)"mod-reason"); g_mod.id = -1; g_mod.priority = PJSIP_MOD_PRIORITY_TRANSPORT_LAYER + 1; g_mod.on_rx_request = &sniff;
}

static void on_reg(pjsua_acc_id acc, pjsua_reg_info *ri) {
    int code = 0, exp = 0, st = 0; std::string txt;
    if (ri && ri->cbparam) { code = ri->cbparam->code; exp = ri->cbparam->expiration; txt = S(ri->cbparam->reason); st = ri->cbparam->status; }
    emit("{\"ev\":\"reg\",\"acc\":" + std::to_string(acc) + ",\"code\":" + std::to_string(code) + ",\"expires\":" + std::to_string(exp) +
         ",\"status\":" + std::to_string(st) + ",\"text\":\"" + jesc(txt) + "\"}");
}
static void on_incoming(pjsua_acc_id acc, pjsua_call_id id, pjsip_rx_data *r) {
    static const char *want[] = {"From", "P-Asserted-Identity", "P-Preferred-Identity", "Remote-Party-ID", "Diversion", "History-Info",
                                 "Referred-By", "To", "Contact", "Privacy", "P-Called-Party-ID", "Alert-Info"};
    pjsip_msg *m = r->msg_info.msg; std::string h; char buf[2048];
    for (pjsip_hdr *p = m->hdr.next; p != &m->hdr; p = p->next) {
        for (auto w : want) if (!pj_stricmp2(&p->name, w)) {
            int n = pjsip_hdr_print_on(p, buf, sizeof buf - 1); if (n <= 0) break;
            std::string line(buf, n); size_t c = line.find(':');
            if (c != std::string::npos) { size_t s = line.find_first_not_of(" \t", c + 1); line = s == std::string::npos ? "" : line.substr(s); }
            if (!h.empty()) h += ","; h += "{\"n\":\"" + std::string(w) + "\",\"v\":\"" + jesc(line) + "\"}"; break;
        }
    }
    unsigned others = pjsua_call_get_count() > 0 ? pjsua_call_get_count() - 1 : 0;
    bool busy = others >= 2;
    emit("{\"ev\":\"incoming\",\"id\":" + std::to_string(id) + ",\"acc\":" + std::to_string(acc) + ",\"busy\":" + (busy ? "true" : "false") +
         ",\"sipid\":\"" + jesc(r->msg_info.cid ? S(r->msg_info.cid->id) : "") + "\",\"headers\":[" + h + "]}");
    if (busy) pjsua_call_hangup(id, 486, 0, 0); else pjsua_call_answer(id, 180, 0, 0);
}
static void on_state(pjsua_call_id id, pjsip_event *) {
    pjsua_call_info ci; if (pjsua_call_get_info(id, &ci) != PJ_SUCCESS) return;
    std::string rs;
    if (ci.state == PJSIP_INV_STATE_DISCONNECTED) {
        std::lock_guard<std::mutex> l(g_rmx); auto it = g_reason.find(S(ci.call_id));
        if (it != g_reason.end()) { rs = it->second; g_reason.erase(it); }
    }
    if (ci.state == PJSIP_INV_STATE_EARLY && ci.role == PJSIP_ROLE_UAC && ci.last_status == 180 && ci.media_status != PJSUA_CALL_MEDIA_ACTIVE) ringback(id);
    if (ci.state >= PJSIP_INV_STATE_CONNECTING) ringback_stop(id);
    emit("{\"ev\":\"call\",\"id\":" + std::to_string(id) + ",\"state\":" + std::to_string(ci.state) + ",\"code\":" + std::to_string(ci.last_status) +
         ",\"reason\":\"" + jesc(S(ci.last_status_text)) + "\",\"reasonHdr\":\"" + jesc(rs) + "\",\"uac\":" + (ci.role == PJSIP_ROLE_UAC ? "true" : "false") +
         ",\"sipid\":\"" + jesc(S(ci.call_id)) + "\",\"secs\":" + std::to_string(ci.connect_duration.sec) + "}");
    if (ci.state == PJSIP_INV_STATE_DISCONNECTED && ci.role == PJSIP_ROLE_UAC && (ci.last_status == 486 || ci.last_status == 600) && pjsua_call_get_count() <= 1) {
        tone_play({td(425, 0, 480, 480, 3500), td(425, 0, 480, 480, 3500), td(425, 0, 480, 480, 3500)}, false);
        g_w.post([] { Sleep(2600); });       // let the busy tone finish before the device closes
    }
    audio_sync();
}
static void on_media(pjsua_call_id id) {
    pjsua_call_info ci; if (pjsua_call_get_info(id, &ci) != PJ_SUCCESS) return;
    std::string codec; int rate = 0;
    for (unsigned i = 0; i < ci.media_cnt; i++) {
        if (ci.media[i].type != PJMEDIA_TYPE_AUDIO) continue;
        int slot = ci.media[i].stream.aud.conf_slot;
        auto ms = ci.media[i].status;
        if (slot >= 0 && (ms == PJSUA_CALL_MEDIA_ACTIVE || ms == PJSUA_CALL_MEDIA_REMOTE_HOLD)) {
            pjsua_conf_connect(slot, 0);
            if (ms == PJSUA_CALL_MEDIA_ACTIVE) pjsua_conf_connect(0, slot);
            ringback_stop(id);
        } else if (slot >= 0) { pjsua_conf_disconnect(slot, 0); pjsua_conf_disconnect(0, slot); }
        pjsua_stream_info si;
        if (pjsua_call_get_stream_info(id, i, &si) == PJ_SUCCESS && si.type == PJMEDIA_TYPE_AUDIO) { codec = S(si.info.aud.fmt.encoding_name); rate = si.info.aud.fmt.clock_rate; }
        break;
    }
    emit("{\"ev\":\"media\",\"id\":" + std::to_string(id) + ",\"status\":" + std::to_string(ci.media_status) + ",\"codec\":\"" + jesc(codec) + "\",\"rate\":" + std::to_string(rate) + "}");
    audio_sync();
}
static void on_log(int level, const char *data, int) { if (g_log) g_log(level, data); }

// ---------------------------------------------------------------- exports
struct StartCfg {
    const char *bindIp, *nameservers, *stun, *recDev, *playDev, *testWav;
    int transport, localPort, ec, nullAudio, nsMode; float nsLim;
};
API int sp_start(const StartCfg *c, EventCb ev, LogCb lg, char *err, int errlen) {
    g_event = ev; g_log = lg;
    auto fail = [&](pj_status_t st, const char *where) {
        char e[PJ_ERR_MSG_SIZE]; pj_strerror(st, e, sizeof e);
        snprintf(err, errlen, "%s: %s", where, e); g_w.join(); pjsua_destroy(); return (int)st;
    };
    pj_status_t st = pjsua_create(); if (st) return fail(st, "create");
    ensure_thread();
    pjsip_cfg()->endpt.disable_tcp_switch = PJ_TRUE;
    pjsua_config cfg; pjsua_config_default(&cfg);
    cfg.max_calls = 4; cfg.user_agent = pj_str((char *)"trueSIP/1.0");
    std::vector<std::string> ns; { std::string s = c->nameservers ? c->nameservers : ""; size_t p = 0;
        while (p < s.size()) { size_t q = s.find(',', p); if (q == std::string::npos) q = s.size(); if (q > p && ns.size() < 4) ns.push_back(s.substr(p, q - p)); p = q + 1; } }
    for (size_t i = 0; i < ns.size(); i++) cfg.nameserver[i] = pj_str((char *)ns[i].c_str());
    cfg.nameserver_count = (unsigned)ns.size();
    if (c->stun && *c->stun) { cfg.stun_srv_cnt = 1; cfg.stun_srv[0] = pj_str((char *)c->stun); cfg.stun_ignore_failure = PJ_TRUE; }
    cfg.cb.on_reg_state2 = &on_reg; cfg.cb.on_incoming_call = &on_incoming; cfg.cb.on_call_state = &on_state; cfg.cb.on_call_media_state = &on_media;
    pjsua_logging_config lc; pjsua_logging_config_default(&lc);
    lc.level = 4; lc.console_level = 4; lc.msg_logging = PJ_TRUE; lc.cb = &on_log;
    lc.decor = PJ_LOG_HAS_TIME | PJ_LOG_HAS_MICRO_SEC | PJ_LOG_HAS_SENDER | PJ_LOG_HAS_NEWLINE | PJ_LOG_HAS_CR;
    pjsua_media_config mc; pjsua_media_config_default(&mc);
    mc.clock_rate = 48000; mc.snd_clock_rate = 48000; mc.channel_count = 1; mc.audio_frame_ptime = 20; mc.no_vad = PJ_TRUE; mc.ec_tail_len = 0; mc.quality = 8;
    st = pjsua_init(&cfg, &lc, &mc); if (st) return fail(st, "init");
    init_mod(); pjsip_endpt_register_module(pjsua_get_pjsip_endpt(), &g_mod);
    pjsua_transport_config tc; pjsua_transport_config_default(&tc);
    tc.port = c->localPort; if (c->bindIp && *c->bindIp) tc.bound_addr = pj_str((char *)c->bindIp);
    pjsip_transport_type_e tt = c->transport == 2 ? PJSIP_TRANSPORT_TLS : c->transport == 1 ? PJSIP_TRANSPORT_TCP : PJSIP_TRANSPORT_UDP;
    if (tt == PJSIP_TRANSPORT_TLS) tc.tls_setting.verify_server = PJ_TRUE;
    st = pjsua_transport_create(tt, &tc, 0); if (st) return fail(st, "transport");
    st = pjsua_start(); if (st) return fail(st, "start");
    pjsua_codec_info ci[64]; unsigned n = 64; pjsua_enum_codecs(ci, &n);
    for (unsigned i = 0; i < n; i++) {
        std::string id = S(ci[i].codec_id); pj_uint8_t p = 0;
        if (!id.rfind("G722/16000", 0)) p = 250; else if (!id.rfind("PCMA/8000", 0)) p = 240; else if (!id.rfind("PCMU/8000", 0)) p = 230;
        pj_str_t cid = pj_str((char *)id.c_str()); pjsua_codec_set_priority(&cid, p);
    }
    g_pool = pjsua_pool_create("core", 4000, 4000);
    g_conf = pjsua_set_no_snd_dev();
    pj_bzero(&g_fport, sizeof g_fport); pj_str_t nm = pj_str((char *)"filter");
    pjmedia_port_info_init(&g_fport.info, &nm, PJMEDIA_SIG_CLASS_PORT_AUD('L', 'F'), 48000, 1, 16, SPF);
    g_fport.get_frame = &fp_get; g_fport.put_frame = &fp_put;
    if (pjmedia_tonegen_create2(g_pool, 0, 48000, 1, SPF, 16, 0, &g_tone) == PJ_SUCCESS && pjsua_conf_add_port(g_pool, g_tone, &g_tone_slot) == PJ_SUCCESS)
        pjsua_conf_connect(g_tone_slot, 0);
    g_rec_dev = c->recDev ? c->recDev : ""; g_play_dev = c->playDev ? c->playDev : ""; g_test_wav = c->testWav ? c->testWav : "";
    g_ec = c->ec; g_null_audio = c->nullAudio != 0; g_ns_mode = c->nsMode; g_ns_lim = c->nsLim; g_mute = false; g_ringback_call = -1;
    g_w.start(); g_w.post(rebuild_filter);
    return 0;
}
API void sp_stop() {
    if (pjsua_get_state() == PJSUA_STATE_NULL) return;
    ensure_thread();
    pjsua_call_hangup_all();
    g_w.post(close_snd); g_w.join();
    if (g_tone_slot >= 0) { pjsua_conf_remove_port(g_tone_slot); g_tone_slot = -1; }
    if (g_tone) { pjmedia_port_destroy(g_tone); g_tone = nullptr; }
    if (g_pool) { pj_pool_release(g_pool); g_pool = nullptr; }
    pjsua_destroy();
    std::lock_guard<std::mutex> l(g_fmx); g_filter.reset();
}
struct AccCfg {
    const char *number, *display, *auth, *password, *domain, *registrar, *proxy, *bindIp;
    int regInterval, transport, srtp, useStun;
};
API int sp_account_add(const AccCfg *a) {
    ensure_thread();
    pjsua_acc_config c; pjsua_acc_config_default(&c);
    const char *tp = a->transport == 2 ? ";transport=tls" : a->transport == 1 ? ";transport=tcp" : "";
    std::string disp = a->display ? a->display : "", q;
    for (char ch : disp) { if (ch == '"' || ch == '\\') q += '\\'; q += ch; }
    std::string id = (q.empty() ? "" : "\"" + q + "\" ") + "<sip:" + a->number + "@" + a->domain + ">";
    std::string reg = std::string("sip:") + a->registrar + tp;
    std::string px = a->proxy && *a->proxy ? std::string("<sip:") + a->proxy + tp + ";lr>" : std::string();
    c.id = pj_str((char *)id.c_str()); c.reg_uri = pj_str((char *)reg.c_str());
    if (!px.empty()) { c.proxy_cnt = 1; c.proxy[0] = pj_str((char *)px.c_str()); }
    c.cred_count = 1; c.cred_info[0].scheme = pj_str((char *)"digest"); c.cred_info[0].realm = pj_str((char *)"*");
    c.cred_info[0].username = pj_str((char *)a->auth); c.cred_info[0].data_type = PJSIP_CRED_DATA_PLAIN_PASSWD; c.cred_info[0].data = pj_str((char *)a->password);
    c.reg_timeout = a->regInterval; c.reg_retry_interval = 30; c.reg_first_retry_interval = 5; c.use_rfc5626 = 0;
    c.ka_interval = 15; c.use_srtp = (pjmedia_srtp_use)a->srtp; c.srtp_secure_signaling = 0;
    c.ice_cfg_use = PJSUA_ICE_CONFIG_USE_CUSTOM; c.ice_cfg.enable_ice = PJ_FALSE;
    c.sip_stun_use = a->useStun ? PJSUA_STUN_USE_DEFAULT : PJSUA_STUN_USE_DISABLED; c.media_stun_use = a->useStun ? PJSUA_STUN_RETRY_ON_FAILURE : PJSUA_STUN_USE_DISABLED;
    // Contact and SDP must tell the same story: both public (STUN) or both private. A mix of the two makes
    // the provider send audio to an unreachable private address.
    if (a->useStun) c.allow_sdp_nat_rewrite = PJ_TRUE;
    else { c.allow_contact_rewrite = 0; c.allow_via_rewrite = 0; c.allow_sdp_nat_rewrite = PJ_FALSE; }
    c.rtp_cfg.port = 40000; c.rtp_cfg.port_range = 2000;
    if (a->bindIp && *a->bindIp) c.rtp_cfg.bound_addr = pj_str((char *)a->bindIp);
    pjsua_acc_id aid = -1;
    pj_status_t st = pjsua_acc_add(&c, PJ_TRUE, &aid);
    return st ? -1 : aid;
}
API int sp_register(int acc, int on) { ensure_thread(); return pjsua_acc_set_registration(acc, on ? PJ_TRUE : PJ_FALSE); }
API int sp_call(int acc, const char *uri) {
    ensure_thread(); pj_str_t u = pj_str((char *)uri); pjsua_call_setting s; pjsua_call_setting_default(&s); s.vid_cnt = 0; s.txt_cnt = 0;
    pjsua_call_id id = -1; pj_status_t st = pjsua_call_make_call(acc, &u, &s, 0, 0, &id);
    if (st) { char e[PJ_ERR_MSG_SIZE]; pj_strerror(st, e, sizeof e); emit("{\"ev\":\"error\",\"text\":\"" + jesc(utf8(e)) + "\"}"); return -1; }
    audio_sync(); return id;
}
API int sp_answer(int id) { ensure_thread(); pjsua_call_setting s; pjsua_call_setting_default(&s); s.vid_cnt = 0; s.txt_cnt = 0; return pjsua_call_answer2(id, &s, 200, 0, 0); }
API int sp_hangup(int id, int code) { ensure_thread(); return pjsua_call_hangup(id, code, 0, 0); }
API int sp_hold(int id, int on) { ensure_thread(); return on ? pjsua_call_set_hold(id, 0) : pjsua_call_reinvite(id, PJSUA_CALL_UNHOLD, 0); }
API void sp_mute(int on) { g_mute = on != 0; }
API int sp_dtmf(int id, const char *d) {
    ensure_thread(); pj_str_t s = pj_str((char *)d);
    pj_status_t st = pjsua_call_dial_dtmf(id, &s);
    if (st) { pjsua_call_send_dtmf_param p; pjsua_call_send_dtmf_param_default(&p); p.method = PJSUA_DTMF_METHOD_SIP_INFO; p.digits = s; st = pjsua_call_send_dtmf(id, &p); }
    if (g_tone) { pjmedia_tone_digit td; pj_bzero(&td, sizeof td); td.digit = d[0]; td.on_msec = 120; td.off_msec = 20; td.volume = 3000; pjmedia_tonegen_play_digits(g_tone, 1, &td, 0); }
    return st;
}
// Received/sent RTP packets of a call; -1 if it has no stream.
API int sp_rtp(int id, int *tx) {
    ensure_thread(); pjsua_call_info ci; *tx = 0;
    if (!pjsua_call_is_active(id) || pjsua_call_get_info(id, &ci) != PJ_SUCCESS) return -1;
    for (unsigned i = 0; i < ci.media_cnt; i++) {
        pjsua_stream_stat st;
        if (ci.media[i].type == PJMEDIA_TYPE_AUDIO && pjsua_call_get_stream_stat(id, i, &st) == PJ_SUCCESS) { *tx = (int)st.rtcp.tx.pkt; return (int)st.rtcp.rx.pkt; }
    }
    return -1;
}
API void sp_wait_beep() { ensure_thread(); tone_play({td(425, 0, 180, 180, 3500), td(425, 0, 180, 20, 3500)}, false); }
API void sp_set_ns(int mode, float lim) {
    g_ns_mode = mode; g_ns_lim = lim;
    if (pjsua_get_state() == PJSUA_STATE_RUNNING) g_w.post(rebuild_filter);
}
API void sp_set_audio(const char *rec, const char *play, int ec) {
    std::string r = rec ? rec : "", p = play ? play : "";
    if (pjsua_get_state() != PJSUA_STATE_RUNNING) return;
    g_w.post([r, p, ec] { g_rec_dev = r; g_play_dev = p; g_ec = ec; if (is_open()) { close_snd(); open_snd(); } });
}
API void sp_refresh_devices() {       // Windows reported a device change
    if (pjsua_get_state() != PJSUA_STATE_RUNNING) return;
    g_w.post([] {
        bool was = is_open(); if (was) close_snd();
        pjmedia_aud_dev_refresh();
        if (was) open_snd();
        emit("{\"ev\":\"devices\"}");
    });
}
API int sp_devices(char *out, int len) {
    ensure_thread(); std::string j = "["; unsigned n = pjmedia_aud_dev_count();
    for (unsigned i = 0; i < n; i++) {
        pjmedia_aud_dev_info inf;
        if (pjmedia_aud_dev_get_info(i, &inf) != PJ_SUCCESS || strcmp(inf.driver, "WASAPI")) continue;
        if (inf.input_count && inf.output_count) continue;     // combined default entry
        if (j.size() > 1) j += ","; j += "{\"name\":\"" + jesc(utf8(inf.name)) + "\",\"capture\":" + (inf.input_count ? "true" : "false") + "}";
    }
    j += "]"; if ((int)j.size() + 1 > len) return -1; memcpy(out, j.c_str(), j.size() + 1); return (int)j.size();
}
API void sp_levels(int *mic, int *filtered, int *worst_us) { *mic = g_mic_level; *filtered = g_out_level; *worst_us = g_proc_us.exchange(0); }
API void sp_set_gain(int automatic, float mic, float spk) { g_auto = automatic != 0; g_mic_gain = mic; g_spk_gain = spk; }
API void sp_gain_info(float *gain_db, float *out_db) { *gain_db = g_info_gain; *out_db = g_info_out; }
API void sp_gain_offline(int automatic, float mic, short *d, int n) { Leveler l; for (int i = 0; i + FR <= n; i += FR) l.process(d + i, automatic != 0, mic); }
// Offline filter for the microphone test. 48 kHz mono, any length; returns 1 on success.
API int sp_ns_offline(int mode, float lim, const short *in, short *out, int n) {
    Filter f(mode, lim); if (!f.usable()) return 0;
    for (int i = 0; i < n; i += FR) {
        short a[FR] = {0}, b[FR]; int k = n - i < FR ? n - i : FR; memcpy(a, in + i, k * 2); f.process(a, b); memcpy(out + i, b, k * 2);
    }
    return 1;
}

// Test helper: runs AEC3 offline on 48 kHz mono 16 bit. The core must be started.
API int sp_aec_offline(const short *far_end, short *mic, int n) {
    ensure_thread(); pj_pool_t *p = pjsua_pool_create("aect", 4000, 4000); pjmedia_echo_state *ec = nullptr;
    if (pjmedia_echo_create2(p, 48000, 1, SPF, 200, 0, PJMEDIA_ECHO_WEBRTC_AEC3, &ec) != PJ_SUCCESS) { pj_pool_release(p); return 0; }
    for (int i = 0; i + SPF <= n; i += SPF) { pjmedia_echo_cancel(ec, mic + i, far_end + i, 0, nullptr); }
    pjmedia_echo_destroy(ec); pj_pool_release(p); return 1;
}
